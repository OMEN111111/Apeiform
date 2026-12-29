using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Apeiform.Contracts;
using Microsoft.Win32.SafeHandles;

namespace Apeiform.Storage;

internal static class StoragePaths
{
    internal const string DocumentTempPrefix = ".apeiform-write-";

    internal static string AbsoluteProjectPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            (OperatingSystem.IsWindows() && (path.StartsWith(@"\\", StringComparison.Ordinal) || path.AsSpan(2).Contains(':'))))
        {
            throw new ProjectException("invalid_path", "Select a fully qualified local project path.");
        }

        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            throw new ProjectException("invalid_path", "The project path is invalid.");
        }
    }

    internal static void EnsureDirectory(string path)
    {
        Check(path);
        Directory.CreateDirectory(path);
        if (Check(path) is not FileAttributes attributes || !attributes.HasFlag(FileAttributes.Directory))
            throw new ProjectException("invalid_path", "A project directory is unavailable.");
    }

    private static readonly HashSet<string> ProtectedTopDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".apeiform",
        "outputs",
    };

    private static readonly HashSet<string> ReservedWindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// Validates and normalizes a project-relative file reference strictly inside <paramref name="projectRoot"/>.
    /// Unified storage-layer enforcement: rejects absolute paths, drive prefixes, Windows NTFS ADS (':'),
    /// control characters, traversal ('..'), trailing dots/spaces, Windows device names, the ENTIRE
    /// protected directories ('.apeiform/*' and 'outputs/*'), and any symlink/junction along the path.
    /// </summary>
    internal static string ValidateProjectRelativeFileRef(string projectRoot, string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new ProjectException("invalid_manifest", "文件引用路径不能为空。");

        // Preserve trailing spaces before segment checks so Windows trailing-space normalization hazards are caught.
        string normalizedSlash = raw.Replace('\\', '/');
        if (normalizedSlash.Length > 260 ||
            normalizedSlash.Any(char.IsControl) ||
            normalizedSlash.StartsWith('/') ||
            normalizedSlash.Contains(':'))
        {
            throw new ProjectException("unsafe_path", $"文件引用路径必须是项目内合法相对路径（禁止绝对路径、盘符与 NTFS ADS）：{raw}");
        }

        string[] segments = normalizedSlash.Split('/');
        if (segments.Length == 0 || segments.Any(seg => seg is ".." or "." or ""))
            throw new ProjectException("unsafe_path", $"文件引用路径不能包含相对上级或空段：{raw}");

        if (OperatingSystem.IsWindows())
        {
            foreach (string seg in segments)
            {
                if (seg.EndsWith('.') || seg.EndsWith(' '))
                    throw new ProjectException("unsafe_path", $"文件引用路径不能包含尾部点号或空格：{raw}");
                string baseName = seg.IndexOf('.') is int dot && dot >= 0 ? seg[..dot] : seg;
                if (ReservedWindowsDeviceNames.Contains(baseName))
                    throw new ProjectException("unsafe_path", $"文件引用路径不能包含 Windows 保留设备名：{raw}");
            }
        }

        // Block ENTIRE protected top-level directories (.apeiform and outputs), not just specific filenames.
        if (ProtectedTopDirectories.Contains(segments[0]))
            throw new ProjectException("unsafe_path", $"文件引用禁止指向受保护目录 {segments[0]}/：{raw}");

        string clean = string.Join('/', segments);
        string fullCandidate;
        try
        {
            fullCandidate = Path.GetFullPath(Path.Combine(projectRoot, clean.Replace('/', Path.DirectorySeparatorChar)));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ProjectException("unsafe_path", $"文件引用路径格式无效：{raw}");
        }

        string rootPrefix = Path.TrimEndingDirectorySeparator(projectRoot) + Path.DirectorySeparatorChar;
        if (!fullCandidate.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            throw new ProjectException("unsafe_path", $"文件引用越出项目根目录：{raw}");

        // Reject any ReparsePoint (symlink/junction) along the resolved path.
        Check(fullCandidate);
        return clean;
    }

    internal static FileAttributes? Check(string absolute)
    {
        var root = Path.GetPathRoot(absolute) ?? throw new ProjectException("invalid_path", "The project path is invalid.");
        var cursor = root;
        var attributes = Attributes(root);
        foreach (var segment in absolute[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            if (OperatingSystem.IsWindows() && (segment.EndsWith('.') || segment.EndsWith(' ')))
                throw new ProjectException("unsafe_path", "Project paths cannot use trailing dots or spaces.");
            cursor = Path.Combine(cursor, segment);
            attributes = Attributes(cursor);
            if (attributes is null)
                break;
            if (attributes.Value.HasFlag(FileAttributes.ReparsePoint))
                throw new ProjectException("unsafe_path", "Symbolic links and junctions are not allowed in project paths.");
        }
        return attributes;
    }

    internal static bool FileExists(string absolute)
    {
        if (Check(absolute) is not FileAttributes attributes)
            return false;
        if (attributes.HasFlag(FileAttributes.Directory))
            throw new ProjectException("invalid_path", "A project file path is occupied by a directory.");
        return true;
    }

    internal static FileStream OpenRead(string absolute)
    {
        if (!FileExists(absolute))
            throw new ProjectException("file_missing", "A file needed for this operation is missing.");
        return new FileStream(absolute, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 128 * 1024, FileOptions.SequentialScan);
    }

    internal static FileStream OpenVerifiedRead(string absolute)
    {
        var stream = OpenRead(absolute);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                const string extendedPrefix = @"\\?\";
                var name = new StringBuilder(512);
                var count = GetFinalPathNameByHandle(stream.SafeFileHandle, name, (uint)name.Capacity, 0);
                if (count >= name.Capacity)
                {
                    name = new StringBuilder(checked((int)count + 1));
                    count = GetFinalPathNameByHandle(stream.SafeFileHandle, name, (uint)name.Capacity, 0);
                }
                if (count == 0 || count >= name.Capacity)
                    throw new ProjectException("storage_io", "The open asset location could not be verified.", true);
                var actual = name.ToString();
                if (actual.StartsWith(extendedPrefix, StringComparison.Ordinal))
                    actual = actual[extendedPrefix.Length..];
                if (!string.Equals(actual, absolute, StringComparison.OrdinalIgnoreCase))
                    throw new ProjectException("unsafe_path", "The open asset is outside its indexed location.");
            }
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal static byte[]? ReadDocument(string absolute)
    {
        if (!FileExists(absolute))
            return null;
        using var file = OpenRead(absolute);
        if (file.Length > 64 * 1024 * 1024)
            throw new ProjectException("document_too_large", "The project document exceeds the supported limit.");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    internal static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal static void WriteDocument(string destination, ReadOnlySpan<byte> bytes, Action verifyCurrent, bool overwrite)
    {
        var directory = Path.GetDirectoryName(destination)!;
        var temp = Path.Combine(directory, $"{DocumentTempPrefix}{Guid.NewGuid():N}.tmp");
        try
        {
            Check(temp);
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            MoveIntoPlace(temp, destination, verifyCurrent, overwrite);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    internal static void MoveIntoPlace(string source, string destination, Action verifyCurrent, bool overwrite)
    {
        int[] delays = [30, 60, 120, 240, 400];
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Check(source);
                Check(destination);
                verifyCurrent();
                File.Move(source, destination, overwrite);
                return;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException io && IsSharingViolation(io))
            {
                if (attempt == delays.Length)
                    throw new ProjectException("save_locked", "The file is in use or write-protected. Close any program holding it, check permissions and try again.", true);
                Thread.Sleep(delays[attempt]);
            }
        }
    }

    /// <summary>
    /// Best-effort delete. Returns true only when the path is confirmed absent afterwards; an I/O failure leaves
    /// the file intact and returns false so callers must NOT assume the rollback completed.
    /// </summary>
    internal static bool TryDelete(string path)
    {
        try
        {
            if (FileExists(path))
                File.Delete(path);
            return !FileExists(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The existing recoverable journal or file is left intact; report the failure honestly.
            return false;
        }
    }

    internal static bool IsSharingViolation(IOException ex) => (ex.HResult & 0xffff) is 32 or 33;

    internal static void ClearOwnedTemps(string directory, string prefix)
    {
        if (Check(directory) is not FileAttributes attributes || !attributes.HasFlag(FileAttributes.Directory))
            return;
        foreach (var path in Directory.EnumerateFiles(directory))
        {
            var name = Path.GetFileName(path);
            if (name.StartsWith(prefix, StringComparison.Ordinal) &&
                name.Length == prefix.Length + 36 && name.EndsWith(".tmp", StringComparison.Ordinal) &&
                Guid.TryParseExact(name.AsSpan(prefix.Length, 32), "N", out _))
            {
                TryDelete(path);
            }
        }
    }

    private static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint size, uint flags);
}
