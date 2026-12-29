using System.Text.Json;
using Apeiform.Contracts;

namespace Apeiform.Backend.Agents;

/// <summary>Normalized Apeiform permission modes (persisted as strings in agent_session.permission_mode).</summary>
public static class AgentPermissionModes
{
    public const string Plan = "plan";
    public const string Ask = "ask";
    public const string AutoSafe = "auto-safe";

    public static readonly string[] All = [Plan, Ask, AutoSafe];

    public static string Normalize(string? mode) =>
        (mode ?? Ask).Trim().ToLowerInvariant() switch
        {
            Plan => Plan,
            AutoSafe => AutoSafe,
            _ => Ask,
        };
}

public sealed record CodexGateVerdict(
    bool AutoAllow,
    bool HardDeny,
    string Reason)
{
    public static CodexGateVerdict RequireApproval { get; } = new(false, false, string.Empty);
}

/// <summary>Which session-wide grants the panel may offer for an approval request (§7.2: L3 never, L1 only inside the workspace).</summary>
public static class CodexSessionGrantPolicy
{
    /// <summary>Only in-workspace file changes (L1) may offer "allow_always"; commands (L3) and out-of-workspace writes never do.</summary>
    public static bool MayOfferSessionGrant(string permissionMode, string method, bool targetInsideWorkspace)
    {
        if (method != "item/fileChange/requestApproval")
            return false;
        return targetInsideWorkspace && AgentPermissionModes.Normalize(permissionMode) != AgentPermissionModes.Plan;
    }
}

/// <summary>
/// Maps the three Apeiform permission modes onto Codex sandbox/approval settings and adjudicates every
/// approval request before it reaches the panel. `approvalPolicy = "untrusted"` is used in all modes so
/// Codex emits a requestApproval for every command execution and file change — including inside the
/// sandbox — which is the only way Apeiform can enforce §7.2 for sandboxed shell commands.
/// </summary>
public static partial class CodexPermissionGate
{
    public sealed record SandboxMapping(string SandboxMode, string ApprovalPolicy, string Reviewer);

    private static readonly string[] ProtectedWorkspaceSegments = [".apeiform", "outputs"];

    /// <summary>
    /// Plan: read-only sandbox, every escalation asks the user, and the gate hard-denies every write/exec.
    /// Ask: workspace-write sandbox, every escalation asks the user; the gate sends every write/exec to the card.
    /// Auto-Safe: workspace-write sandbox, every escalation asks the user; the gate auto-allows only file changes
    /// whose verified target is inside the project workspace (and not under protected directories).
    /// `approvalsReviewer` is always "user" so Codex never delegates to auto_review/guardian.
    /// </summary>
    public static SandboxMapping MapMode(string permissionMode) => AgentPermissionModes.Normalize(permissionMode) switch
    {
        AgentPermissionModes.Plan => new("read-only", "untrusted", "user"),
        _ => new("workspace-write", "untrusted", "user"),
    };

    /// <summary>
    /// Decides an approval request. Fail-closed: a file change without a fully-qualified, verified
    /// in-workspace target never qualifies for auto-allow and goes to the card (or is denied in Plan).
    /// </summary>
    public static CodexGateVerdict Evaluate(string permissionMode, string method, string? grantRoot, string? cwd, string projectRoot)
    {
        string mode = AgentPermissionModes.Normalize(permissionMode);
        bool isFileChange = method == "item/fileChange/requestApproval";

        if (mode == AgentPermissionModes.Plan)
        {
            return new CodexGateVerdict(
                false,
                true,
                isFileChange
                    ? "Plan 模式禁止写入文件；切换到 Ask 或 Auto-Safe 后再执行写操作。"
                    : "Plan 模式禁止执行命令；切换到 Ask 或 Auto-Safe 后再执行。");
        }

        if (!isFileChange || mode != AgentPermissionModes.AutoSafe)
            return CodexGateVerdict.RequireApproval;

        // Auto-Safe: only an explicit, verified, in-workspace file target may be auto-allowed. Never fall back to cwd.
        if (string.IsNullOrWhiteSpace(grantRoot))
        {
            return new CodexGateVerdict(
                false,
                false,
                "该写入未声明明确目标路径，Auto-Safe 不自动放行，需要逐次审批。");
        }

        PathSafety safety = VerifyWorkspaceTarget(grantRoot, projectRoot);
        if (!safety.IsSafe)
        {
            return new CodexGateVerdict(false, false, $"该写入目标无法确认在项目工作区内（{safety.Reason}），Auto-Safe 不自动放行，需要逐次审批。");
        }

        return new CodexGateVerdict(true, false, "Auto-Safe：项目工作区内写入自动放行（已记录审计）。");
    }

    /// <summary>
    /// True only when <paramref name="target"/> is a fully-qualified local path, every existing segment is free of
    /// reparse points, it resolves inside <paramref name="projectRoot"/> (after resolving), and it is not under a
    /// protected workspace directory.
    /// </summary>
    public static bool IsVerifiedWorkspaceTarget(string target, string projectRoot) => VerifyWorkspaceTarget(target, projectRoot).IsSafe;

    internal static PathSafety VerifyWorkspaceTarget(string target, string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(projectRoot))
            return PathSafety.Unsafe("路径为空");

        string fullTarget;
        string fullRoot;
        try
        {
            // Reject UNC / device paths and anything not rooted on a drive (relative, drive-relative "\\x", "\\?\\", "\\.\").
            if (!IsPlainLocalAbsolute(target) || !IsPlainLocalAbsolute(projectRoot))
                return PathSafety.Unsafe("不是本地完全限定路径");

            // Reject trailing dots/spaces on any segment (Win32 normalization hazard).
            foreach (string segment in target.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (segment.EndsWith('.') || segment.EndsWith(' '))
                    return PathSafety.Unsafe("路径段含末尾点号或空格");
            }

            fullTarget = Path.GetFullPath(target);
            fullRoot = Path.GetFullPath(projectRoot);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return PathSafety.Unsafe("路径格式无效");
        }

        // Walk existing segments and refuse any reparse point (symlink / junction), matching StoragePaths.Check.
        string? reparse = FindReparsePoint(fullTarget);
        if (reparse is not null)
            return PathSafety.Unsafe($"路径经过符号链接或联结目录 {reparse}");

        string? rootReparse = FindReparsePoint(fullRoot);
        if (rootReparse is not null)
            return PathSafety.Unsafe("项目根目录经过符号链接或联结目录");

        string trimmedTarget = fullTarget.TrimEnd('\\', '/');
        string trimmedRoot = fullRoot.TrimEnd('\\', '/');
        if (!trimmedTarget.Equals(trimmedRoot, StringComparison.OrdinalIgnoreCase) &&
            !trimmedTarget.StartsWith(trimmedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return PathSafety.Unsafe("位于项目工作区之外");

        string relative = trimmedTarget.Equals(trimmedRoot, StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : trimmedTarget[(trimmedRoot.Length + 1)..];
        string[] parts = relative.Split([Path.DirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 0 && ProtectedWorkspaceSegments.Contains(parts[0], StringComparer.OrdinalIgnoreCase))
            return PathSafety.Unsafe($"受保护目录 {parts[0]}/ 不允许自动写入");

        return PathSafety.Safe;
    }

    private static bool IsPlainLocalAbsolute(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            return false;
        // Drive-relative forms like "D:foo" or "D:" are not fully qualified; require "D:\" exactly.
        if (!Path.IsPathFullyQualified(path))
            return false;
        string? root = Path.GetPathRoot(path);
        return root is not null
            && root.Length == 3
            && char.IsAsciiLetter(root[0])
            && root[1] == ':'
            && (root[2] == '\\' || root[2] == '/');
    }

    private static string? FindReparsePoint(string fullPath)
    {
        string? root = Path.GetPathRoot(fullPath);
        if (root is null)
            return "<root>";
        string cursor = root;
        if (HasReparse(cursor))
            return cursor;
        foreach (string segment in fullPath[root.Length..].Split([Path.DirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            cursor = Path.Combine(cursor, segment);
            try
            {
                // Query attributes directly: File.Exists/Directory.Exists both return false for a dangling
                // symlink, which would otherwise skip the reparse check entirely.
                FileAttributes attributes = File.GetAttributes(cursor);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    return cursor;
            }
            catch (FileNotFoundException)
            {
                break; // segment does not exist yet; remaining segments cannot be inspected
            }
            catch (DirectoryNotFoundException)
            {
                break;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                return cursor; // fail closed
            }
        }

        return null;
    }

    private static bool HasReparse(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException)
        {
            return true; // fail closed
        }
    }

    internal readonly record struct PathSafety(bool IsSafe, string Reason)
    {
        public static PathSafety Safe { get; } = new(true, string.Empty);

        public static PathSafety Unsafe(string reason) => new(false, reason);
    }

    /// <summary>Canonical JSON -> SHA-256 hex so the panel's ArgumentsSha256 binds the exact reviewed payload.</summary>
    public static string ComputeArgumentsSha256(JsonElement paramsElement)
    {
        string canonical;
        try
        {
            canonical = Canonicalize(paramsElement);
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException)
        {
            canonical = paramsElement.GetRawText();
        }
        return AcpClient.ComputePayloadSha256(canonical);
    }

    /// <summary>Sorts object keys so semantically identical params hash identically regardless of server key order.</summary>
    public static string Canonicalize(JsonElement element)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
            WriteCanonical(writer, element);
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (JsonProperty prop in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(prop.Name);
                    WriteCanonical(writer, prop.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (JsonElement item in element.EnumerateArray())
                    WriteCanonical(writer, item);
                writer.WriteEndArray();
                break;
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                writer.WriteNullValue();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(element.GetString());
                break;
            case JsonValueKind.True:
            case JsonValueKind.False:
                writer.WriteBooleanValue(element.GetBoolean());
                break;
            case JsonValueKind.Number:
                if (element.TryGetInt64(out long l))
                    writer.WriteNumberValue(l);
                else
                    writer.WriteNumberValue(element.GetDouble());
                break;
        }
    }
}
