using System.Buffers;
using System.Security.Cryptography;
using Apeiform.Contracts;

namespace Apeiform.Storage;

public sealed partial class ProjectStore
{
    private readonly Dictionary<Guid, Fingerprint> fingerprints = new();

    public void ImportAsset(string sourcePath, string kind) => InProject(() => ImportAssetCore(sourcePath, kind, "clone"));

    public AssetSnapshot ImportAssetWithMode(string sourcePath, string kind, string mode = "clone") =>
        InProject(() => SnapshotAsset(ImportAssetCore(sourcePath, kind, mode)));

    public AssetSnapshot ImportGeneratedAsset(string sourcePath, string kind) =>
        InProject(() => SnapshotAsset(ImportAssetCore(sourcePath, kind, "clone")));

    public Stream OpenAssetRead(Guid assetId, out string extension, out string assetKind)
    {
        var result = InProject(() =>
        {
            var asset = FindAssetRow(assetId);
            var path = ResolveAsset(asset);
            return (File: StoragePaths.OpenVerifiedRead(path), Extension: Path.GetExtension(path), asset.Kind);
        });
        extension = result.Extension;
        assetKind = result.Kind;
        return result.File;
    }

    private AssetRow ImportAssetCore(string sourcePath, string kind, string mode)
    {
        if (mode is not ("clone" or "reference"))
            throw new ProjectException("invalid_request", "Asset import mode must be clone or reference.");
        Recover();
        var source = StoragePaths.AbsoluteProjectPath(sourcePath);
        var extension = Path.GetExtension(source).ToLowerInvariant();
        if (!AssetFormats.Supports(kind, extension))
            throw new ProjectException("invalid_asset", "This file extension does not match the selected asset category.");

        if (mode == "reference")
        {
            var refFingerprint = ValidateAndDigestExternal(source, extension);
            foreach (var asset in AssetRows())
            {
                if (asset.Kind == kind && asset.ExternalPath is not null &&
                    string.Equals(asset.ExternalPath, source, StringComparison.OrdinalIgnoreCase))
                {
                    return asset;
                }
            }
            var refId = Guid.NewGuid();
            var refRelative = $"external/{Id(refId)}{extension}";
            var refRow = new AssetRow(refId, kind, Path.GetFileName(source), refRelative, refFingerprint.Sha, refFingerprint.Size, source);
            database.Transaction(() => WriteAssetRow("asset", refRow));
            fingerprints[refId] = refFingerprint;
            return refRow;
        }

        var assetId = Guid.NewGuid();
        var staging = StagedAssetPath(assetId);
        StoragePaths.EnsureDirectory(Path.GetDirectoryName(staging)!);
        var journaled = false;
        try
        {
            var imported = CopyAndDigest(source, staging, extension);
            foreach (var asset in AssetRows())
            {
                if (asset.ExternalPath is null &&
                    ObserveAsset(asset, force: false)?.Sha == imported.Sha &&
                    ObserveAsset(asset, force: true) is { } current &&
                    current.Sha == imported.Sha && current.Size == imported.Size)
                {
                    return asset;
                }
            }

            var relative = AssetRelativePath(assetId, kind, extension);
            var pending = new AssetRow(assetId, kind, Path.GetFileName(source), relative, imported.Sha, imported.Size, null);
            database.Transaction(() => WriteAssetRow("asset_intent", pending));
            journaled = true;
            ApplyAssetIntent(pending, validateStage: false);
            fingerprints[assetId] = imported with { ModifiedUtc = File.GetLastWriteTimeUtc(ResolveAsset(pending)) };
            return pending;
        }
        finally
        {
            if (!journaled)
                StoragePaths.TryDelete(staging);
        }
    }

    private static Fingerprint ValidateAndDigestExternal(string source, string extension)
    {
        using var file = StoragePaths.OpenVerifiedRead(source);
        if (file.Length <= 0)
            throw new ProjectException("invalid_asset", "The selected asset file is empty.");
        var head = new byte[4096];
        var headerLength = file.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        AssetFormats.CheckHeader(extension, head.AsSpan(0, headerLength), file.Length);
        file.Position = 0;
        var modified = File.GetLastWriteTimeUtc(file.SafeFileHandle);
        return DigestFile(file, modified);
    }

    private static Fingerprint CopyAndDigest(string source, string staging, string extension)
    {
        using var from = StoragePaths.OpenVerifiedRead(source);
        StoragePaths.Check(staging);
        using var to = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.SequentialScan);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var head = new byte[4096];
        var headerLength = from.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        AssetFormats.CheckHeader(extension, head.AsSpan(0, headerLength), from.Length);
        to.Write(head.AsSpan(0, headerLength));
        digest.AppendData(head.AsSpan(0, headerLength));
        long size = headerLength;
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            int count;
            while ((count = from.Read(buffer.AsSpan())) > 0)
            {
                to.Write(buffer.AsSpan(0, count));
                digest.AppendData(buffer.AsSpan(0, count));
                size = checked(size + count);
            }
            to.Flush(flushToDisk: true);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        if (size != from.Length)
            throw new ProjectException("invalid_asset", "The source file changed during import. Try again.", true);
        return new Fingerprint(Convert.ToHexStringLower(digest.GetHashAndReset()), size, DateTime.MinValue);
    }

    private void RecoverAssets()
    {
        foreach (var pending in database.Query(
            "SELECT id, kind, name, relative_path, imported_sha, imported_size, external_path FROM asset_intent WHERE external_path IS NULL ORDER BY rowid", ReadAssetRow))
        {
            ApplyAssetIntent(pending, validateStage: true);
        }
    }

    private void ApplyAssetIntent(AssetRow asset, bool validateStage)
    {
        var resolved = ResolveAsset(asset);
        var temporary = StagedAssetPath(asset.Id);
        if (StoragePaths.FileExists(resolved))
        {
            var existing = DigestFile(resolved);
            if (existing.Sha != asset.ImportedSha || existing.Size != asset.ImportedSize)
                throw Conflict("The imported asset destination already exists with different contents.");
        }
        else
        {
            if (!StoragePaths.FileExists(temporary))
                throw Corrupt("The pending import is missing its staged asset.");
            if (validateStage)
            {
                var staged = DigestFile(temporary);
                if (staged.Sha != asset.ImportedSha || staged.Size != asset.ImportedSize)
                    throw Conflict("A staged asset was modified while the project was closed.");
            }
            StoragePaths.EnsureDirectory(Path.GetDirectoryName(resolved)!);
            StoragePaths.MoveIntoPlace(temporary, resolved, () => RequireAbsent(resolved), overwrite: false);
        }

        database.Transaction(() =>
        {
            WriteAssetRow("asset", asset);
            database.Execute("DELETE FROM asset_intent WHERE id=?", Id(asset.Id));
        });
        StoragePaths.TryDelete(temporary);
    }

    private AssetSnapshot[] AssetSnapshots() => AssetRows().Select(SnapshotAsset).ToArray();

    private AssetSnapshot SnapshotAsset(AssetRow asset)
    {
        var fingerprint = ObserveAsset(asset, force: false);
        return new AssetSnapshot(asset.Id, asset.Kind, asset.Name, asset.RelativePath,
            fingerprint?.Sha ?? asset.ImportedSha, fingerprint?.Size ?? asset.ImportedSize,
            ChangedOnDisk: fingerprint is not null && fingerprint.Sha != asset.ImportedSha, Missing: fingerprint is null,
            StorageMode: asset.ExternalPath is not null ? "reference" : "clone", ExternalPath: asset.ExternalPath);
    }

    private Fingerprint? ObserveAsset(AssetRow asset, bool force)
    {
        var path = ResolveAsset(asset);
        if (!StoragePaths.FileExists(path))
        {
            fingerprints.Remove(asset.Id);
            return null;
        }
        using var file = StoragePaths.OpenVerifiedRead(path);
        var modified = File.GetLastWriteTimeUtc(file.SafeFileHandle);
        if (!force && fingerprints.TryGetValue(asset.Id, out var cached) && cached.Size == file.Length && cached.ModifiedUtc == modified)
            return cached;
        var current = DigestFile(file, modified);
        fingerprints[asset.Id] = current;
        return current;
    }

    private static Fingerprint DigestFile(string path)
    {
        using var file = StoragePaths.OpenVerifiedRead(path);
        return DigestFile(file, File.GetLastWriteTimeUtc(file.SafeFileHandle));
    }

    private static Fingerprint DigestFile(FileStream file, DateTime modified) =>
        new(Convert.ToHexStringLower(SHA256.HashData(file)), file.Length, modified);

    private List<AssetRow> AssetRows() => database.Query(
        "SELECT id, kind, name, relative_path, imported_sha, imported_size, external_path FROM asset ORDER BY rowid", ReadAssetRow);

    private AssetRow FindAssetRow(Guid assetId) => database.Query(
        "SELECT id, kind, name, relative_path, imported_sha, imported_size, external_path FROM asset WHERE id=?", ReadAssetRow, Id(assetId)).SingleOrDefault()
        ?? throw new ProjectException("asset_missing", "The selected asset no longer exists in this project.");

    private static AssetRow ReadAssetRow(SqliteDatabase.Statement row) =>
        new(ReadId(row.Text(0)), row.Text(1), row.Text(2), row.Text(3), row.Text(4), row.Integer(5), row.TextOrNull(6));

    private void WriteAssetRow(string table, AssetRow asset)
    {
        database.Execute($"INSERT INTO {table}(id, kind, name, relative_path, imported_sha, imported_size, external_path) VALUES(?, ?, ?, ?, ?, ?, ?)",
            Id(asset.Id), asset.Kind, asset.Name, asset.RelativePath, asset.ImportedSha, asset.ImportedSize, asset.ExternalPath);
    }

    private string ResolveAsset(AssetRow asset)
    {
        if (!string.IsNullOrWhiteSpace(asset.ExternalPath))
        {
            var external = StoragePaths.AbsoluteProjectPath(asset.ExternalPath);
            var externalExt = Path.GetExtension(external).ToLowerInvariant();
            if (!AssetFormats.Supports(asset.Kind, externalExt))
                throw new ProjectException("unsafe_path", "An indexed external asset path has an unsupported extension.");
            return external;
        }
        var extension = Path.GetExtension(asset.RelativePath);
        if (!AssetFormats.Supports(asset.Kind, extension) || asset.RelativePath != AssetRelativePath(asset.Id, asset.Kind, extension))
            throw new ProjectException("unsafe_path", "An indexed asset path is invalid or leaves the project.");
        return Path.Combine(root, asset.RelativePath.Replace('/', Path.DirectorySeparatorChar));
    }

    private static string AssetRelativePath(Guid id, string kind, string extension)
    {
        var name = Id(id) + extension;
        return kind == "model" ? $"assets/model/{Id(id)}/original/{name}" : $"assets/{kind}/{name}";
    }

    private string StagedAssetPath(Guid id) => Path.Combine(root, SystemDirectoryName, "incoming", Id(id) + ".tmp");

    private sealed record AssetRow(Guid Id, string Kind, string Name, string RelativePath, string ImportedSha, long ImportedSize, string? ExternalPath = null);

    private sealed record Fingerprint(string Sha, long Size, DateTime ModifiedUtc);
}
