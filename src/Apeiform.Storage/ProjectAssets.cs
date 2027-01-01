using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Apeiform.Contracts;

namespace Apeiform.Storage;

public sealed record ResolvedAssetFile(
    Guid AssetId,
    string FullPath,
    string Extension,
    string Kind,
    string Sha256,
    long SizeBytes,
    string Name,
    string ProjectRoot,
    bool IsExternal);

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

    public ResolvedAssetFile ResolveAssetForProcessing(Guid assetId) => InProject(() =>
    {
        Recover();
        var asset = FindAssetRow(assetId);
        var path = ResolveAsset(asset);
        Fingerprint current;
        using (var verified = StoragePaths.OpenVerifiedRead(path))
        {
            var modified = File.GetLastWriteTimeUtc(verified.SafeFileHandle);
            if (!fingerprints.TryGetValue(asset.Id, out var cached) || cached.Size != verified.Length || cached.ModifiedUtc != modified)
            {
                current = DigestFile(verified, modified);
                fingerprints[asset.Id] = current;
            }
            else
            {
                current = cached;
            }
        }
        return new ResolvedAssetFile(asset.Id, path, Path.GetExtension(path).ToLowerInvariant(), asset.Kind,
            current.Sha, current.Size, asset.Name, root, asset.ExternalPath is not null);
    });

    public AssetDeletePlan InspectDeleteAsset(Guid assetId) => InProject(() =>
    {
        Recover();
        return InspectDeleteAssetCore(assetId, out _, out _);
    });

    public DeleteAssetResult DeleteAsset(Guid assetId, bool detachCanvasRefs = false, bool detachHistoryRefs = false, string deleteMode = "recycle") => InProject(() =>
    {
        Recover();
        if (deleteMode is not ("recycle" or "permanent"))
            throw new ProjectException("invalid_request", "Delete mode must be recycle or permanent.");
        var plan = InspectDeleteAssetCore(assetId, out var asset, out var fullPath);
        if (plan.ActiveTaskCount > 0)
            throw new ProjectException("asset_in_use", "This asset is used by queued or running tasks. Cancel or wait for those tasks first.");
        if (plan.CanvasRefs.Length > 0 && !detachCanvasRefs)
            throw new ProjectException("asset_referenced_canvas", "Confirm detaching canvas references before deleting this asset.");
        if (plan.HistoryRefCount > 0 && !detachHistoryRefs)
            throw new ProjectException("asset_referenced_history", "Confirm detaching task history references before deleting this asset.");

        bool fileDeleted = false;
        string disposition;
        if (asset.ExternalPath is not null)
        {
            disposition = "unlinked-external";
        }
        else
        {
            string assetsRoot = Path.GetFullPath(Path.Combine(root, "assets")) + Path.DirectorySeparatorChar;
            string verifiedFull = Path.GetFullPath(fullPath);
            if (!verifiedFull.StartsWith(assetsRoot, StringComparison.OrdinalIgnoreCase))
                throw new ProjectException("unsafe_path", "Asset file path leaves the project assets folder.");
            if (!StoragePaths.FileExists(verifiedFull))
            {
                disposition = "already-missing";
            }
            else if (deleteMode == "recycle")
            {
                if (!TrySendToRecycleBin(verifiedFull))
                    throw new ProjectException("recycle_bin_unavailable", "Could not move the file to the Recycle Bin. Confirm permanent deletion if you want to remove it directly.");
                fileDeleted = true;
                disposition = "recycled";
            }
            else
            {
                StoragePaths.Check(verifiedFull);
                File.Delete(verifiedFull);
                fileDeleted = true;
                disposition = "deleted-permanent";
            }
        }

        if (plan.CanvasRefs.Length > 0)
            DetachAssetFromCanvases(assetId);

        database.Transaction(() =>
        {
            if (detachHistoryRefs)
                database.Execute("DELETE FROM history_asset_ref WHERE asset_id=?", Id(assetId));
            database.Execute("DELETE FROM asset WHERE id=?", Id(assetId));
        });
        fingerprints.Remove(assetId);
        TryDeleteAssetCaches(assetId, asset.ImportedSha);

        var canvases = CanvasRows().Select(row => ReadIndexedCanvas(row).ToSnapshot()).ToArray();
        var snapshot = new ProjectSnapshot(manifest.ProjectId, manifest.Name, ManifestPath, canvases, AssetSnapshots());
        return new DeleteAssetResult(snapshot, fileDeleted, disposition);
    });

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

    private AssetDeletePlan InspectDeleteAssetCore(Guid assetId, out AssetRow asset, out string fullPath)
    {
        asset = FindAssetRow(assetId);
        fullPath = ResolveAsset(asset);
        var tasks = database.Query(ReadTasksSql + " ORDER BY rowid", ReadStoredTask).ToArray();
        var usages = new List<CanvasAssetUsage>();
        foreach (var row in CanvasRows())
        {
            var doc = ReadIndexedCanvas(row);
            var hidden = doc.Graph?.HiddenOutputIds.ToHashSet() ?? [];
            int count = 0;
            if (doc.Graph is { } graph)
            {
                foreach (var node in graph.Nodes)
                {
                    if (node.Kind == "asset" && node.AssetId == assetId) count++;
                    if (node.AgentResult?.PreviewAssetId == assetId) count++;
                    if (node.MultiView?.Slots is { } slots)
                        count += slots.Count(s => s?.AssetId == assetId);
                    if (node.Keyframes is { } kf)
                    {
                        if (kf.FirstAssetId == assetId) count++;
                        if (kf.LastAssetId == assetId) count++;
                    }
                }
            }
            foreach (var task in tasks)
            {
                if (task.CanvasId != doc.CanvasId) continue;
                count += task.Outputs.Count(o => o.AssetId == assetId && !hidden.Contains(o.NodeId));
            }
            if (count == 0 && doc.AssetIds.Contains(assetId)) count = 1;
            if (count > 0) usages.Add(new CanvasAssetUsage(doc.CanvasId, doc.Name, count));
        }
        int historyRefs = checked((int)database.Query("SELECT COUNT(*) FROM history_asset_ref WHERE asset_id=?",
            row => row.Integer(0), Id(assetId)).Single());
        int activeTasks = tasks.Count(t =>
            t.Status is "queued" or "waiting" or "running" &&
            (t.Inputs.Any(i => i.AssetId == assetId) || t.Outputs.Any(o => o.AssetId == assetId)));
        bool supportsRecycle = OperatingSystem.IsWindows() && asset.ExternalPath is null;
        return new AssetDeletePlan(
            asset.Id, asset.Name, asset.Kind,
            asset.ExternalPath is not null ? "reference" : "clone",
            fullPath, [.. usages], historyRefs, activeTasks, supportsRecycle);
    }

    private void DetachAssetFromCanvases(Guid assetId)
    {
        var tasks = database.Query(ReadTasksSql + " ORDER BY rowid", ReadStoredTask).ToArray();
        foreach (var row in CanvasRows())
        {
            var doc = ReadIndexedCanvas(row);
            var matchingOutputs = tasks
                .Where(t => t.CanvasId == doc.CanvasId)
                .SelectMany(t => t.Outputs)
                .Where(o => o.AssetId == assetId)
                .Select(o => o.NodeId)
                .ToHashSet();
            bool hasInGraph = doc.Graph?.Nodes.Any(n =>
                n.AssetId == assetId ||
                n.AgentResult?.PreviewAssetId == assetId ||
                n.MultiView?.Slots?.Any(s => s?.AssetId == assetId) == true ||
                n.Keyframes?.FirstAssetId == assetId ||
                n.Keyframes?.LastAssetId == assetId ||
                (n.Kind == "task-output" && matchingOutputs.Contains(n.Id))) == true;
            var existingHidden = doc.Graph?.HiddenOutputIds.ToHashSet() ?? [];
            bool hasVisibleOutput = matchingOutputs.Any(id => !existingHidden.Contains(id));
            if (!doc.AssetIds.Contains(assetId) && !hasInGraph && !hasVisibleOutput)
                continue;

            var graph = doc.Graph ?? LegacyGraph(doc.CanvasId, doc.AssetIds);
            var updatedNodes = new List<CanvasNode>(graph.Nodes.Length);
            foreach (var node in graph.Nodes)
            {
                if (node.Kind == "asset" && node.AssetId == assetId) continue;
                if (node.Kind == "task-output" && matchingOutputs.Contains(node.Id)) continue;
                var nextNode = node;
                if (node.AgentResult?.PreviewAssetId == assetId)
                {
                    nextNode = nextNode with
                    {
                        AgentResult = nextNode.AgentResult! with { PreviewAssetId = null },
                    };
                }
                if (node.Kind == "multiview" && node.MultiView is { } mv)
                {
                    var nextSlots = mv.Slots.Where(s => s?.AssetId != assetId).ToArray();
                    if (nextSlots.Length != mv.Slots.Length)
                        nextNode = nextNode with { MultiView = mv with { Slots = nextSlots } };
                }
                if (node.Kind == "keyframe-pair" && node.Keyframes is { } kf &&
                    (kf.FirstAssetId == assetId || kf.LastAssetId == assetId))
                {
                    nextNode = nextNode with
                    {
                        Keyframes = new KeyframesData(
                            kf.FirstAssetId == assetId ? null : kf.FirstAssetId,
                            kf.LastAssetId == assetId ? null : kf.LastAssetId),
                    };
                }
                updatedNodes.Add(nextNode);
            }
            var nextHidden = graph.HiddenOutputIds.Concat(matchingOutputs).Distinct().ToArray();
            var nextGraph = graph with { Nodes = [.. updatedNodes], HiddenOutputIds = nextHidden };
            var nextAssetIds = doc.AssetIds.Where(id => id != assetId)
                .Concat(CollectGraphAssetIds(nextGraph))
                .Distinct()
                .ToArray();
            WriteCanvas(new CanvasDocument(CanvasSchemaVersion, doc.CanvasId, checked(doc.Revision + 1), doc.Name, nextAssetIds, nextGraph), row);
        }
    }

    private void TryDeleteAssetCaches(Guid assetId, string sha256)
    {
        string cacheRoot = Path.Combine(root, SystemDirectoryName, "cache");
        string idHex = Id(assetId);
        foreach (string folder in new[] { "posters", "proxies", "waveforms" })
        {
            string dir = Path.Combine(cacheRoot, folder);
            if (StoragePaths.Check(dir) is not FileAttributes attr || !attr.HasFlag(FileAttributes.Directory))
                continue;
            foreach (string file in Directory.EnumerateFiles(dir))
            {
                string name = Path.GetFileName(file);
                if (name.Contains(idHex, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrEmpty(sha256) && name.Contains(sha256, StringComparison.OrdinalIgnoreCase)))
                {
                    StoragePaths.TryDelete(file);
                }
            }
        }
    }

    private static bool TrySendToRecycleBin(string fullPath)
    {
        if (!OperatingSystem.IsWindows()) return false;
        StoragePaths.Check(fullPath);
        const uint FO_DELETE = 3;
        const ushort FOF_SILENT = 0x0004;
        const ushort FOF_NOCONFIRMATION = 0x0010;
        const ushort FOF_ALLOWUNDO = 0x0040;
        const ushort FOF_NOERRORUI = 0x0400;
        var op = new SHFILEOPSTRUCTW
        {
            hwnd = IntPtr.Zero,
            wFunc = FO_DELETE,
            pFrom = fullPath + "\0",
            pTo = null,
            fFlags = FOF_SILENT | FOF_NOCONFIRMATION | FOF_ALLOWUNDO | FOF_NOERRORUI,
            fAnyOperationsAborted = false,
            hNameMappings = IntPtr.Zero,
            lpszProgressTitle = null,
        };
        int result = SHFileOperationW(ref op);
        return result == 0 && !op.fAnyOperationsAborted && !File.Exists(fullPath);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCTW
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCTW lpFileOp);

    private sealed record AssetRow(Guid Id, string Kind, string Name, string RelativePath, string ImportedSha, long ImportedSize, string? ExternalPath = null);

    private sealed record Fingerprint(string Sha, long Size, DateTime ModifiedUtc);
}
