using System.Collections.Concurrent;
using Apeiform.Contracts;
using Apeiform.Storage;

namespace Apeiform.Backend.Manifests;

public sealed class ManifestManager : IDisposable
{
    private const int ProjectBusyMaxRetries = 3;
    private static readonly TimeSpan ProjectBusyRetryDelay = TimeSpan.FromMilliseconds(150);

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _projectGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<ResourceKey, byte> _verifiedManifests = new();
    private readonly ConcurrentDictionary<ResourceKey, byte> _verifiedItems = new();
    private volatile bool _disposed;

    public async Task<ManifestSummary[]> ListAsync(ManifestListRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string path = NormalizeManifestPath(request.ManifestPath);
        ManifestSummary[] list = await WithProjectAsync(path, store => store.ListManifests(), ct).ConfigureAwait(false);
        foreach (ManifestSummary item in list)
            _verifiedManifests[new ResourceKey(path, item.ManifestId)] = 0;
        return list;
    }

    public async Task<ManifestDocument> GetAsync(ManifestGetRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (request.ManifestId == Guid.Empty)
            throw new BackendException("invalid-payload", "需要有效的资产清单 ID。");
        string path = NormalizeManifestPath(request.ManifestPath);
        var key = new ResourceKey(path, request.ManifestId);

        ManifestDocument? doc = await WithProjectAsync(path, store => store.GetManifest(request.ManifestId), ct).ConfigureAwait(false);
        if (doc is null)
        {
            if (HasResourceInOtherProject(_verifiedManifests, key))
                throw new BackendException("manifest-project-mismatch", "无权跨项目访问其他项目的资产清单。");
            throw new ProjectException("manifest_missing", "指定的资产清单不存在。");
        }

        RecordManifestOwnership(path, doc);
        return doc;
    }

    public async Task<ManifestDocument> CreateAsync(ManifestCreateRequest request, string verifiedActor = "agent", CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string path = NormalizeManifestPath(request.ManifestPath);
        ManifestDocument doc = await WithProjectAsync(
            path,
            store => store.CreateManifest(
                request.Name,
                request.CanvasId,
                request.GridUnitMeters,
                request.CoordinatePreset,
                request.Notes,
                verifiedActor),
            ct).ConfigureAwait(false);
        RecordManifestOwnership(path, doc);
        return doc;
    }

    public async Task<ManifestDocument> UpdateAsync(ManifestUpdateRequest request, string verifiedActor = "agent", CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (request.ManifestId == Guid.Empty)
            throw new BackendException("invalid-payload", "需要有效的资产清单 ID。");
        string path = NormalizeManifestPath(request.ManifestPath);
        await EnsureManifestNotOwnedElsewhereAsync(path, request.ManifestId, ct).ConfigureAwait(false);

        ManifestDocument doc = await WithProjectAsync(
            path,
            store => store.UpdateManifestMetadata(
                request.ManifestId,
                request.ExpectedRevision,
                request.Name,
                request.GridUnitMeters,
                request.CoordinatePreset,
                request.Notes,
                verifiedActor),
            ct).ConfigureAwait(false);
        RecordManifestOwnership(path, doc);
        return doc;
    }

    public async Task<bool> DeleteAsync(ManifestDeleteRequest request, string verifiedActor = "agent", CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (request.ManifestId == Guid.Empty)
            return false;
        string path = NormalizeManifestPath(request.ManifestPath);
        await EnsureManifestNotOwnedElsewhereAsync(path, request.ManifestId, ct).ConfigureAwait(false);

        bool deleted = await WithProjectAsync(
            path,
            store => store.DeleteManifest(request.ManifestId, verifiedActor),
            ct).ConfigureAwait(false);
        if (deleted)
            _verifiedManifests.TryRemove(new ResourceKey(path, request.ManifestId), out _);
        return deleted;
    }

    public async Task<ManifestNextCodeResult> NextCodeAsync(ManifestNextCodeRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string path = NormalizeManifestPath(request.ManifestPath);
        string code = await WithProjectAsync(
            path,
            store => store.GetNextManifestItemCode(request.Category),
            ct).ConfigureAwait(false);
        return new ManifestNextCodeResult(code[..1], code);
    }

    public async Task<ManifestItemDetail> GetItemAsync(ManifestItemGetRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (request.ManifestId == Guid.Empty || request.ItemId == Guid.Empty)
            throw new BackendException("invalid-payload", "需要有效的资产清单与条目 ID。");
        string path = NormalizeManifestPath(request.ManifestPath);
        await EnsureManifestNotOwnedElsewhereAsync(path, request.ManifestId, ct).ConfigureAwait(false);

        try
        {
            ManifestItemDetail detail = await WithProjectAsync(
                path,
                store => store.GetManifestItemDetail(request.ManifestId, request.ItemId),
                ct).ConfigureAwait(false);
            _verifiedManifests[new ResourceKey(path, request.ManifestId)] = 0;
            _verifiedItems[new ResourceKey(path, request.ItemId)] = 0;
            return detail;
        }
        catch (ProjectException ex) when (ex.Code is "manifest_missing" or "manifest_item_missing")
        {
            if (HasResourceInOtherProject(_verifiedItems, new ResourceKey(path, request.ItemId)) ||
                HasResourceInOtherProject(_verifiedManifests, new ResourceKey(path, request.ManifestId)))
            {
                throw new BackendException("manifest-project-mismatch", "无权跨项目访问其他项目的清单条目。");
            }
            throw;
        }
    }

    public async Task<ManifestItem> CreateItemAsync(ManifestItemCreateRequest request, string verifiedActor = "agent", CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (request.ManifestId == Guid.Empty || request.Item is null)
            throw new BackendException("invalid-payload", "需要有效的资产清单 ID 与条目数据。");
        string path = NormalizeManifestPath(request.ManifestPath);
        await EnsureManifestNotOwnedElsewhereAsync(path, request.ManifestId, ct).ConfigureAwait(false);

        ManifestItem created = await WithProjectAsync(
            path,
            store => store.CreateManifestItem(request.ManifestId, request.Item, verifiedActor, request.ChangeNote),
            ct).ConfigureAwait(false);
        _verifiedManifests[new ResourceKey(path, request.ManifestId)] = 0;
        _verifiedItems[new ResourceKey(path, created.ItemId)] = 0;
        return created;
    }

    public async Task<ManifestItem> UpdateItemAsync(ManifestItemUpdateRequest request, string verifiedActor = "agent", CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (request.ManifestId == Guid.Empty || request.ItemId == Guid.Empty || request.Item is null)
            throw new BackendException("invalid-payload", "需要有效的资产清单 ID、条目 ID 与条目数据。");
        string path = NormalizeManifestPath(request.ManifestPath);
        await EnsureManifestNotOwnedElsewhereAsync(path, request.ManifestId, ct).ConfigureAwait(false);

        try
        {
            ManifestItem updated = await WithProjectAsync(
                path,
                store => store.UpdateManifestItem(
                    request.ManifestId,
                    request.ItemId,
                    request.ExpectedRevision,
                    request.Item,
                    verifiedActor,
                    request.ChangeNote),
                ct).ConfigureAwait(false);
            _verifiedManifests[new ResourceKey(path, request.ManifestId)] = 0;
            _verifiedItems[new ResourceKey(path, updated.ItemId)] = 0;
            return updated;
        }
        catch (ProjectException ex) when (ex.Code is "manifest_missing" or "manifest_item_missing")
        {
            if (HasResourceInOtherProject(_verifiedItems, new ResourceKey(path, request.ItemId)) ||
                HasResourceInOtherProject(_verifiedManifests, new ResourceKey(path, request.ManifestId)))
            {
                throw new BackendException("manifest-project-mismatch", "无权跨项目修改其他项目的清单条目。");
            }
            throw;
        }
    }

    public async Task<ManifestItemDeleteResult> DeleteItemAsync(ManifestItemDeleteRequest request, string verifiedActor = "agent", CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (request.ManifestId == Guid.Empty || request.ItemId == Guid.Empty)
            throw new BackendException("invalid-payload", "需要有效的资产清单 ID 与条目 ID。");
        string path = NormalizeManifestPath(request.ManifestPath);
        await EnsureManifestNotOwnedElsewhereAsync(path, request.ManifestId, ct).ConfigureAwait(false);

        try
        {
            ManifestItemDeleteResult result = await WithProjectAsync(
                path,
                store => store.DeleteManifestItem(
                    request.ManifestId,
                    request.ItemId,
                    request.ExpectedRevision,
                    request.DetachDependents,
                    verifiedActor),
                ct).ConfigureAwait(false);
            if (result.Deleted)
                _verifiedItems.TryRemove(new ResourceKey(path, request.ItemId), out _);
            return result;
        }
        catch (ProjectException ex) when (ex.Code is "manifest_missing" or "manifest_item_missing")
        {
            if (HasResourceInOtherProject(_verifiedItems, new ResourceKey(path, request.ItemId)) ||
                HasResourceInOtherProject(_verifiedManifests, new ResourceKey(path, request.ManifestId)))
            {
                throw new BackendException("manifest-project-mismatch", "无权跨项目删除其他项目的清单条目。");
            }
            throw;
        }
    }

    public async Task<ManifestItem> DecideItemAsync(ManifestItemDecideRequest request, string verifiedActor = "agent", CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (request.ManifestId == Guid.Empty || request.ItemId == Guid.Empty)
            throw new BackendException("invalid-payload", "需要有效的资产清单 ID 与条目 ID。");
        string path = NormalizeManifestPath(request.ManifestPath);
        await EnsureManifestNotOwnedElsewhereAsync(path, request.ManifestId, ct).ConfigureAwait(false);

        try
        {
            ManifestItem updated = await WithProjectAsync(
                path,
                store => store.DecideManifestItem(
                    request.ManifestId,
                    request.ItemId,
                    request.ExpectedRevision,
                    request.ExpectedContentSha256,
                    request.Decision,
                    request.Note,
                    request.TargetStatus,
                    verifiedActor),
                ct).ConfigureAwait(false);
            _verifiedManifests[new ResourceKey(path, request.ManifestId)] = 0;
            _verifiedItems[new ResourceKey(path, updated.ItemId)] = 0;
            return updated;
        }
        catch (ProjectException ex) when (ex.Code is "manifest_missing" or "manifest_item_missing")
        {
            if (HasResourceInOtherProject(_verifiedItems, new ResourceKey(path, request.ItemId)) ||
                HasResourceInOtherProject(_verifiedManifests, new ResourceKey(path, request.ManifestId)))
            {
                throw new BackendException("manifest-project-mismatch", "无权跨项目审批其他项目的清单条目。");
            }
            throw;
        }
    }

    public async Task<ManifestExportResult> ExportJsonAsync(ManifestExportRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (request.ManifestId == Guid.Empty)
            throw new BackendException("invalid-payload", "需要有效的资产清单 ID。");
        string path = NormalizeManifestPath(request.ManifestPath);
        await EnsureManifestNotOwnedElsewhereAsync(path, request.ManifestId, ct).ConfigureAwait(false);

        ManifestExportResult exported = await WithProjectAsync(
            path,
            store => store.ExportManifestJson(request.ManifestId),
            ct).ConfigureAwait(false);
        _verifiedManifests[new ResourceKey(path, request.ManifestId)] = 0;
        return exported;
    }

    public async Task<ManifestImportResult> ImportJsonAsync(ManifestImportRequest request, string verifiedActor = "agent", CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string path = NormalizeManifestPath(request.ManifestPath);
        if (request.TargetManifestId is Guid targetId && targetId != Guid.Empty)
            await EnsureManifestNotOwnedElsewhereAsync(path, targetId, ct).ConfigureAwait(false);

        ManifestImportResult imported = await WithProjectAsync(
            path,
            store => store.ImportManifestJson(
                request.Json,
                request.TargetManifestId,
                request.ConflictStrategy,
                request.CanvasId,
                verifiedActor),
            ct).ConfigureAwait(false);
        RecordManifestOwnership(path, imported.Manifest);
        return imported;
    }

    public async Task<ManifestGateDecideResult> DecideGateAsync(ManifestGateDecideRequest request, string verifiedActor = "agent", CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string path = NormalizeManifestPath(request.ManifestPath);

        return await WithProjectAsync(
            path,
            store => store.DecideConfirmationGate(
                request.CanvasId,
                request.ExpectedCanvasRevision,
                request.RequestId,
                request.GateNodeId,
                request.GateCode,
                request.Decision,
                request.Note,
                verifiedActor),
            ct).ConfigureAwait(false);
    }

    public async Task<ManifestAuditEntry[]> ListAuditAsync(ManifestAuditListRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string path = NormalizeManifestPath(request.ManifestPath);
        if (request.ManifestId is Guid mid && mid != Guid.Empty)
            await EnsureManifestNotOwnedElsewhereAsync(path, mid, ct).ConfigureAwait(false);

        return await WithProjectAsync(
            path,
            store => store.ListManifestAudit(request.ManifestId, request.GateNodeId, request.ItemCode, request.Limit),
            ct).ConfigureAwait(false);
    }

    private void RecordManifestOwnership(string normalizedPath, ManifestDocument doc)
    {
        _verifiedManifests[new ResourceKey(normalizedPath, doc.ManifestId)] = 0;
        foreach (ManifestItem item in doc.Items)
            _verifiedItems[new ResourceKey(normalizedPath, item.ItemId)] = 0;
    }

    private async Task EnsureManifestNotOwnedElsewhereAsync(string normalizedPath, Guid manifestId, CancellationToken ct)
    {
        var key = new ResourceKey(normalizedPath, manifestId);
        if (_verifiedManifests.ContainsKey(key))
            return;

        bool existsInCaller = await WithProjectAsync(
            normalizedPath,
            store => store.GetManifest(manifestId) is not null,
            ct).ConfigureAwait(false);
        if (existsInCaller)
        {
            _verifiedManifests[key] = 0;
            return;
        }

        if (HasResourceInOtherProject(_verifiedManifests, key))
            throw new BackendException("manifest-project-mismatch", "无权跨项目访问其他项目的资产清单。");
    }

    private static bool HasResourceInOtherProject(ConcurrentDictionary<ResourceKey, byte> map, ResourceKey callerKey)
    {
        foreach (ResourceKey existing in map.Keys)
        {
            if (existing.ResourceId == callerKey.ResourceId &&
                !string.Equals(existing.ManifestPath, callerKey.ManifestPath, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private async Task<T> WithProjectAsync<T>(string normalizedManifestPath, Func<ProjectStore, T> action, CancellationToken ct)
    {
        SemaphoreSlim gate = _projectGates.GetOrAdd(normalizedManifestPath, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using var project = ProjectStore.Open(normalizedManifestPath);
                    return action(project);
                }
                catch (ProjectException ex) when (ex.Code == "project_busy" && attempt < ProjectBusyMaxRetries)
                {
                    await Task.Delay(ProjectBusyRetryDelay, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private static string NormalizeManifestPath(string manifestPath)
    {
        if (string.IsNullOrWhiteSpace(manifestPath))
            throw new BackendException("invalid-payload", "必须提供有效的项目清单路径。");
        try
        {
            return Path.GetFullPath(manifestPath.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new BackendException("invalid-payload", "项目清单路径格式无效。");
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        foreach (SemaphoreSlim gate in _projectGates.Values)
            gate.Dispose();
        _projectGates.Clear();
    }

    private readonly struct ResourceKey(string manifestPath, Guid resourceId) : IEquatable<ResourceKey>
    {
        public string ManifestPath { get; } = manifestPath;
        public Guid ResourceId { get; } = resourceId;

        public bool Equals(ResourceKey other) =>
            ResourceId == other.ResourceId &&
            string.Equals(ManifestPath, other.ManifestPath, StringComparison.OrdinalIgnoreCase);

        public override bool Equals(object? obj) => obj is ResourceKey other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(ManifestPath), ResourceId);
    }
}
