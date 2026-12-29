using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Apeiform.Contracts;

namespace Apeiform.Backend.Mcp;

public sealed class McpSessionGrant : IDisposable
{
    private const int ReplayWindowSize = 256;
    private readonly object _replayLock = new();
    private readonly HashSet<long> _seenSequences = [];
    private readonly byte[] _secretKey;
    private long _maxSequence;
    private volatile bool _revoked;
    private string _permissionMode;
    private readonly object _canvasLock = new();
    private Guid? _canvasId;

    internal McpSessionGrant(
        string tokenId,
        byte[] secretKey,
        string manifestPath,
        string projectName,
        Guid sessionId,
        string channelId,
        Guid? canvasId,
        string permissionMode,
        DateTimeOffset issuedAt,
        DateTimeOffset expiresAt)
    {
        TokenId = tokenId;
        _secretKey = secretKey;
        ManifestPath = manifestPath;
        ProjectName = projectName;
        SessionId = sessionId;
        ChannelId = channelId;
        _canvasId = canvasId;
        _permissionMode = permissionMode;
        IssuedAt = issuedAt;
        ExpiresAt = expiresAt;
    }

    public string TokenId { get; }

    public string ManifestPath { get; }

    public string ProjectName { get; }

    public Guid SessionId { get; }

    public string ChannelId { get; }

    public Guid? CanvasId
    {
        get { lock (_canvasLock) return _canvasId; }
    }

    public string PermissionMode => Volatile.Read(ref _permissionMode);

    public DateTimeOffset IssuedAt { get; }

    public DateTimeOffset ExpiresAt { get; }

    public bool Revoked => _revoked;

    public bool IsExpired => DateTimeOffset.UtcNow > ExpiresAt;

    internal ReadOnlySpan<byte> SecretKeySpan => _secretKey;

    internal void UpdateMode(string permissionMode) => Volatile.Write(ref _permissionMode, permissionMode);

    internal void UpdateCanvas(Guid? canvasId)
    {
        lock (_canvasLock)
            _canvasId = canvasId;
    }

    /// <summary>
    /// Pins a canvas ID onto this grant once (when issued without an explicit canvas).
    /// Returns the effective bound canvas ID; once bound, callers cannot switch canvases.
    /// </summary>
    internal Guid PinCanvasIfUnset(Guid canvasId)
    {
        lock (_canvasLock)
        {
            if (_canvasId is null || _canvasId == Guid.Empty)
                _canvasId = canvasId;
            return _canvasId.Value;
        }
    }

    internal bool TryConsumeSequence(long sequence)
    {
        if (sequence <= 0)
            return false;
        lock (_replayLock)
        {
            if (sequence <= _maxSequence - ReplayWindowSize)
                return false;
            if (sequence > _maxSequence)
            {
                _maxSequence = sequence;
                long floor = _maxSequence - ReplayWindowSize;
                _seenSequences.RemoveWhere(s => s <= floor);
            }
            return _seenSequences.Add(sequence);
        }
    }

    internal McpGrantInfo ToPublicInfo() => new(
        TokenId,
        ManifestPath,
        ProjectName,
        SessionId,
        ChannelId,
        CanvasId,
        PermissionMode,
        IssuedAt,
        ExpiresAt,
        Revoked);

    public void Dispose()
    {
        _revoked = true;
        CryptographicOperations.ZeroMemory(_secretKey);
    }
}

/// <summary>
/// Manages short-lived, project+session-bound, strictly in-memory MCP session grants.
/// Secrets are never persisted to disk, never placed in command-line arguments, and never logged.
/// Every MCP IPC request is verified via constant-time HMAC-SHA256 + RFC 6479 sliding replay window.
/// </summary>
public sealed class McpAuthManager : IDisposable
{
    public static readonly TimeSpan DefaultGrantTtl = TimeSpan.FromMinutes(20);
    public static readonly TimeSpan MaxGrantTtl = TimeSpan.FromMinutes(60);

    private readonly ConcurrentDictionary<string, McpSessionGrant> _grants = new(StringComparer.Ordinal);
    private volatile bool _enabled;
    private volatile bool _disposed;

    public McpAuthManager(bool initialEnabled = true)
    {
        _enabled = initialEnabled;
    }

    public bool Enabled => _enabled;

    public void SetEnabled(bool enabled)
    {
        _enabled = enabled;
        if (!enabled)
            RevokeAll();
    }

    public (McpGrantInfo Info, string CompositeSecretToken) IssueGrant(
        string manifestPath,
        string projectName,
        Guid sessionId,
        string channelId,
        Guid? canvasId,
        string permissionMode,
        TimeSpan? ttl = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_enabled)
            throw new BackendException("mcp-disabled", "Apeiform 本机 MCP 服务当前已在设置页关闭。");
        if (string.IsNullOrWhiteSpace(manifestPath))
            throw new BackendException("invalid-payload", "签发 MCP 令牌必须绑定有效的项目路径。");
        if (sessionId == Guid.Empty)
            throw new BackendException("invalid-payload", "签发 MCP 令牌必须绑定有效的会话 ID。");
        if (string.IsNullOrWhiteSpace(channelId))
            throw new BackendException("invalid-payload", "签发 MCP 令牌必须绑定有效的 Agent 渠道 ID。");

        string normalizedPath = Path.GetFullPath(manifestPath.Trim());
        string normalizedChannel = channelId.Trim().ToLowerInvariant();
        string cleanName = string.IsNullOrWhiteSpace(projectName) ? Path.GetFileName(Path.GetDirectoryName(normalizedPath) ?? "Project") : projectName.Trim();
        TimeSpan effectiveTtl = ttl is { } t && t > TimeSpan.Zero
            ? (t > MaxGrantTtl ? MaxGrantTtl : t)
            : DefaultGrantTtl;

        PruneExpired();

        string tokenId = "mcp-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        byte[] secretKey = RandomNumberGenerator.GetBytes(32);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var grant = new McpSessionGrant(
            tokenId,
            secretKey,
            normalizedPath,
            cleanName,
            sessionId,
            normalizedChannel,
            canvasId,
            permissionMode,
            now,
            now + effectiveTtl);

        _grants[tokenId] = grant;
        string composite = $"{tokenId}:{Convert.ToBase64String(secretKey)}";
        return (grant.ToPublicInfo(), composite);
    }

    internal McpSessionGrant? VerifyRequest(WireRequest request)
    {
        if (_disposed || !_enabled)
            return null;
        if (string.IsNullOrWhiteSpace(request.McpTokenId) ||
            string.IsNullOrWhiteSpace(request.McpProof) ||
            request.RequestId == Guid.Empty ||
            request.McpSequence is not long seq ||
            seq <= 0)
        {
            return null;
        }

        if (!_grants.TryGetValue(request.McpTokenId, out McpSessionGrant? grant))
            return null;

        if (grant.Revoked || grant.IsExpired)
        {
            if (_grants.TryRemove(grant.TokenId, out McpSessionGrant? expired))
                expired.Dispose();
            return null;
        }

        if (!PipeProtocol.VerifyMcpProof(grant.SecretKeySpan, grant.TokenId, request))
            return null;

        if (!grant.TryConsumeSequence(seq))
            return null;

        return grant;
    }

    public void UpdateSessionMode(Guid sessionId, string permissionMode)
    {
        foreach (McpSessionGrant grant in _grants.Values)
        {
            if (grant.SessionId == sessionId && !grant.Revoked)
                grant.UpdateMode(permissionMode);
        }
    }

    public void UpdateSessionCanvas(Guid sessionId, Guid? canvasId)
    {
        foreach (McpSessionGrant grant in _grants.Values)
        {
            if (grant.SessionId == sessionId && !grant.Revoked)
                grant.UpdateCanvas(canvasId);
        }
    }

    public bool RevokeGrant(string tokenId)
    {
        if (string.IsNullOrWhiteSpace(tokenId))
            return false;
        if (_grants.TryRemove(tokenId.Trim(), out McpSessionGrant? grant))
        {
            grant.Dispose();
            return true;
        }
        return false;
    }

    public int RevokeSessionGrants(Guid sessionId)
    {
        int count = 0;
        foreach (string key in _grants.Keys.ToArray())
        {
            if (_grants.TryGetValue(key, out McpSessionGrant? g) && g.SessionId == sessionId &&
                _grants.TryRemove(key, out McpSessionGrant? removed))
            {
                removed.Dispose();
                count++;
            }
        }
        return count;
    }

    public int RevokeProjectGrants(string manifestPath)
    {
        if (string.IsNullOrWhiteSpace(manifestPath))
            return 0;
        string normalized = Path.GetFullPath(manifestPath.Trim());
        int count = 0;
        foreach (string key in _grants.Keys.ToArray())
        {
            if (_grants.TryGetValue(key, out McpSessionGrant? g) &&
                string.Equals(g.ManifestPath, normalized, StringComparison.OrdinalIgnoreCase) &&
                _grants.TryRemove(key, out McpSessionGrant? removed))
            {
                removed.Dispose();
                count++;
            }
        }
        return count;
    }

    public int RevokeAll()
    {
        int count = 0;
        foreach (string key in _grants.Keys.ToArray())
        {
            if (_grants.TryRemove(key, out McpSessionGrant? removed))
            {
                removed.Dispose();
                count++;
            }
        }
        return count;
    }

    public McpGrantInfo[] ListActiveGrants()
    {
        PruneExpired();
        return _grants.Values
            .Where(g => !g.Revoked && !g.IsExpired)
            .OrderByDescending(g => g.IssuedAt)
            .Select(g => g.ToPublicInfo())
            .ToArray();
    }

    public static bool TryParseCompositeToken(string? raw, out string tokenId, out byte[] secretKey)
    {
        tokenId = string.Empty;
        secretKey = [];
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        string trimmed = raw.Trim();
        int sep = trimmed.IndexOf(':');
        if (sep <= 0 || sep >= trimmed.Length - 1)
            return false;
        string id = trimmed[..sep];
        string b64 = trimmed[(sep + 1)..];
        if (!id.StartsWith("mcp-", StringComparison.Ordinal) || id.Length is < 8 or > 64)
            return false;
        try
        {
            byte[] decoded = Convert.FromBase64String(b64);
            if (decoded.Length != 32)
                return false;
            tokenId = id;
            secretKey = decoded;
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private void PruneExpired()
    {
        foreach (string key in _grants.Keys.ToArray())
        {
            if (_grants.TryGetValue(key, out McpSessionGrant? g) && (g.Revoked || g.IsExpired) &&
                _grants.TryRemove(key, out McpSessionGrant? removed))
            {
                removed.Dispose();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        RevokeAll();
    }
}
