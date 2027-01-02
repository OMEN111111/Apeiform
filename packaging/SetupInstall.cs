using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

internal static class SetupInstall
{
    private const string Manifest = ".apeiform-install.sha256";
    private const string Owner = "target.txt";
    private const string Journal = "changes.tsv";
    private const string Commit = "complete";
    private static readonly string[] Required = { "Apeiform.exe", "Apeiform.dll", "Uninstall-Apeiform.ps1", "Uninstall-Apeiform.cmd" };

    internal static string NormalizeTarget(string path)
    {
        string root = string.IsNullOrWhiteSpace(path) ? null : Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root) || (!root.EndsWith("\\", StringComparison.Ordinal) && !root.StartsWith("\\\\", StringComparison.Ordinal)) ||
            path.StartsWith("\\\\?\\", StringComparison.Ordinal) || path.StartsWith("\\\\.\\", StringComparison.Ordinal))
            throw Problem("请选择绝对安装路径。", "Choose an absolute installation directory.");

        string target = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        if (target.Length <= Path.GetPathRoot(target).Length || Path.GetDirectoryName(target) == null)
            throw Problem("请选择磁盘下的文件夹。", "Choose a subdirectory. A drive root cannot be an installation directory.");
        CheckPath(target);
        return target;
    }

    internal static bool IsUpgrade(string target)
    {
        target = NormalizeTarget(target);
        string work = WorkPath(target);
        CheckPath(work);
        if (Directory.Exists(work) && File.Exists(Path.Combine(work, Journal)))
        {
            RequireOwner(work, target);
            return true;
        }
        return ReadExistingInstall(target) != null;
    }

    internal static void Install(string path, Action<string> progress)
    {
        string target = NormalizeTarget(path);
        string parent = Path.GetDirectoryName(target);
        string work = WorkPath(target);
        string lockPath = work + ".lock";
        Directory.CreateDirectory(parent);
        CheckPath(lockPath);
        using (OpenLease(lockPath))
        {
            CheckRunning(target);
            Recover(target, work);
            var previous = ReadExistingInstall(target);
            Directory.CreateDirectory(work);
            WriteMarker(Path.Combine(work, Owner), target);
            string payload = Path.Combine(work, "payload");
            string backup = Path.Combine(work, "backup");
            Directory.CreateDirectory(payload);
            List<Change> changes = null;
            try
            {
                Report(progress, "正在展开并校验程序文件…", "Extracting and checking program files…");
                var incoming = Extract(payload);
                changes = Plan(target, previous, incoming, payload);
                CheckRunning(target);
                // The complete plan is committed to disk before the first destination file changes.
                var records = new List<string>();
                foreach (var item in changes)
                    records.Add((item.Before ?? "-") + "\t" + (item.After ?? "-") + "\t" + item.Path);
                WriteMarker(Path.Combine(work, Journal), string.Join("\n", records));

                Report(progress, previous == null ? "正在安装程序…" : "正在替换程序文件…",
                    previous == null ? "Installing the application…" : "Replacing program files…");
                foreach (var item in changes) Apply(target, payload, backup, item);
                WriteMarker(Path.Combine(work, Commit), "complete");
            }
            catch
            {
                if (changes != null && File.Exists(Path.Combine(work, Journal)))
                {
                    try { Rollback(target, payload, backup, changes); }
                    catch (Exception error)
                    {
                        throw new IOException(Setup.Text("本次安装未完成。原程序文件保存在安装缓存中，请关闭占用文件的程序后重新运行安装器以恢复。",
                            "Setup could not finish restoring the previous installation. Close applications using the folder, then run Setup again to recover the saved files."), error);
                    }
                }
                TryClean(work);
                throw;
            }
            TryClean(work);
        }
    }

    private static FileStream OpenLease(string path)
    {
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (IOException error)
        {
            if ((error.HResult & 0xffff) != 32 && (error.HResult & 0xffff) != 33) throw;
            throw Problem("已有安装器正在处理此目录。", "Another setup process is using this installation directory.");
        }
    }

    private static string WorkPath(string target)
    {
        using (var digest = SHA256.Create())
        {
            string key = Hex(digest.ComputeHash(Encoding.UTF8.GetBytes(target.ToUpperInvariant()))).Substring(0, 24);
            return Path.Combine(Path.GetDirectoryName(target), ".apeiform-setup-" + key);
        }
    }

    private static void Recover(string target, string work)
    {
        CheckPath(work);
        if (!Directory.Exists(work)) return;
        string[] entries = Directory.GetFileSystemEntries(work);
        if (entries.Length == 1 && IsIncompleteOwner(entries[0], target))
        {
            DeleteWork(work);
            return;
        }
        if (entries.Length != 0)
        {
            RequireOwner(work, target);
            string done = Path.Combine(work, Commit);
            string journal = Path.Combine(work, Journal);
            CheckPath(done);
            CheckPath(journal);
            if (File.Exists(done))
            {
                if (File.ReadAllText(done, Encoding.UTF8) != "complete") throw InvalidManifest();
            }
            else if (File.Exists(journal))
            {
                if (new FileInfo(journal).Length > 8 * 1024 * 1024) throw InvalidManifest();
                var changes = new List<Change>();
                var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string line in File.ReadLines(journal, Encoding.UTF8))
                {
                    string[] fields = line.Split('\t');
                    if (fields.Length != 3 || (fields[0] != "-" && !IsHash(fields[0])) || (fields[1] != "-" && !IsHash(fields[1])) ||
                        (fields[0] == "-" && fields[1] == "-") || !unique.Add(fields[2])) throw InvalidManifest();
                    ResolveFile(target, fields[2], true);
                    changes.Add(new Change(fields[2], fields[0] == "-" ? null : fields[0], fields[1] == "-" ? null : fields[1]));
                }
                Rollback(target, Path.Combine(work, "payload"), Path.Combine(work, "backup"), changes);
            }
        }
        DeleteWork(work);
    }

    private static bool IsIncompleteOwner(string path, string target)
    {
        if (Path.GetFileName(path) != Owner + ".tmp") return false;
        CheckPath(path);
        byte[] expected = Encoding.UTF8.GetBytes(target);
        if (!File.Exists(path) || new FileInfo(path).Length > expected.Length) return false;
        byte[] partial = File.ReadAllBytes(path);
        for (int index = 0; index < partial.Length; index++)
            if (partial[index] != expected[index]) return false;
        return true;
    }

    private static void RequireOwner(string work, string target)
    {
        string owner = Path.Combine(work, Owner);
        CheckPath(owner);
        if (!File.Exists(owner) || new FileInfo(owner).Length > 8192 || !string.Equals(File.ReadAllText(owner, Encoding.UTF8), target, StringComparison.OrdinalIgnoreCase))
            throw Problem("安装缓存无法核验，请检查所选路径。", "The existing setup cache could not be verified for this destination.");
    }

    private static Dictionary<string, string> ReadExistingInstall(string target)
    {
        CheckPath(target);
        if (File.Exists(target)) throw Problem("安装位置指向一个文件。", "The installation destination is a file.");
        if (!Directory.Exists(target) || Directory.GetFileSystemEntries(target).Length == 0) return null;
        string manifest = Path.Combine(target, Manifest);
        string portable = Path.Combine(target, "portable.txt");
        CheckPath(manifest);
        if (File.Exists(manifest) && Attributes(portable) != null)
            throw Problem(
                "检测到便携版压缩包（portable.txt）被解压覆盖到了安装版目录。禁止用便携包覆盖安装目录；请先移走或删除 portable.txt（不要删除 UserData）后重新运行安装器。",
                "Detected a portable package marker (portable.txt) extracted over an existing Setup directory. Never extract a portable archive onto a Setup directory; remove portable.txt (keep UserData) and run Setup again.");
        if (!File.Exists(manifest) || Attributes(portable) != null)
            throw Problem("请选择空文件夹，或选择通过安装器安装的 Apeiform 目录。", "Choose an empty directory or an Apeiform directory created by Setup.");
        if (new FileInfo(manifest).Length > 4 * 1024 * 1024) throw InvalidManifest();

        var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in File.ReadLines(manifest, Encoding.UTF8))
        {
            string[] fields = line.Split('\t');
            if (fields.Length != 2 || !IsHash(fields[0]) || entries.ContainsKey(fields[1])) throw InvalidManifest();
            ResolveFile(target, fields[1], false);
            entries.Add(fields[1], fields[0]);
        }
        foreach (string file in Required)
            if (!entries.ContainsKey(file)) throw InvalidManifest();
        return entries;
    }

    private static Dictionary<string, string> Extract(string payload)
    {
        var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Apeiform.Payload"))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
        using (var digest = SHA256.Create())
        {
            foreach (var entry in archive.Entries)
            {
                if (entry.Name.Length == 0) continue;
                string relative = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                string file = ResolveFile(payload, relative, false);
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                {
                    using (Stream input = entry.Open()) input.CopyTo(output);
                    output.Flush(true);
                    output.Position = 0;
                    entries.Add(relative, Hex(digest.ComputeHash(output)));
                }
            }
        }
        foreach (string name in Required)
            if (!entries.ContainsKey(name)) throw InvalidManifest();
        var lines = new List<string>();
        foreach (var file in entries) lines.Add(file.Value + "\t" + file.Key);
        File.WriteAllLines(Path.Combine(payload, Manifest), lines, new UTF8Encoding(true));
        return entries;
    }

    private static List<Change> Plan(string target, Dictionary<string, string> old, Dictionary<string, string> next, string payload)
    {
        var changes = new List<Change>();
        foreach (var file in next)
        {
            string existing = ResolveFile(target, file.Key, false);
            CheckPath(existing);
            if (Directory.Exists(existing) || (File.Exists(existing) && (old == null || !old.ContainsKey(file.Key))))
                throw Problem("安装路径与现有文件冲突，请先移开此项。\n" + file.Key,
                    "Move this conflicting file or folder before continuing.\n" + file.Key);
            string original = File.Exists(existing) ? Hash(existing) : null;
            if (!SameHash(original, file.Value)) changes.Add(new Change(file.Key, original, file.Value));
        }
        if (old != null)
        {
            foreach (var file in old)
            {
                if (next.ContainsKey(file.Key)) continue;
                string existing = ResolveFile(target, file.Key, false);
                CheckPath(existing);
                if (File.Exists(existing) && SameHash(Hash(existing), file.Value)) changes.Add(new Change(file.Key, file.Value, null));
            }
        }
        string beforeManifest = old == null ? null : Hash(Path.Combine(target, Manifest));
        string afterManifest = Hash(Path.Combine(payload, Manifest));
        if (!SameHash(beforeManifest, afterManifest)) changes.Add(new Change(Manifest, beforeManifest, afterManifest));
        return changes;
    }

    private static void Apply(string target, string payload, string backup, Change change)
    {
        string current = ResolveFile(target, change.Path, true);
        string staged = ResolveFile(payload, change.Path, true);
        string saved = ResolveFile(backup, change.Path, true);
        CheckPath(current);
        if (Directory.Exists(current) || !SameHash(File.Exists(current) ? Hash(current) : null, change.Before))
            throw Problem("安装期间目标文件发生变化，请重试。", "A destination file changed while Setup was running. Try again.");
        if (change.Before != null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(saved));
            if (change.After != null) File.Replace(staged, current, saved);
            else File.Move(current, saved);
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(current));
            File.Move(staged, current);
        }
    }

    private static void Rollback(string target, string payload, string backup, List<Change> changes)
    {
        for (int index = changes.Count - 1; index >= 0; index--)
        {
            Change change = changes[index];
            string current = ResolveFile(target, change.Path, true);
            string saved = ResolveFile(backup, change.Path, true);
            string staged = ResolveFile(payload, change.Path, true);
            CheckPath(saved);
            CheckPath(staged);
            if (change.Before != null && File.Exists(saved))
            {
                CheckPath(current);
                if (!SameHash(Hash(saved), change.Before)) throw InvalidManifest();
                if (File.Exists(current))
                {
                    string hash = Hash(current);
                    if (SameHash(hash, change.Before)) continue;
                    if (!SameHash(hash, change.After)) throw InvalidManifest();
                    File.Replace(saved, current, null);
                }
                else File.Move(saved, current);
            }
            else if (change.Before == null && !File.Exists(staged) && File.Exists(current))
            {
                CheckPath(current);
                if (!SameHash(Hash(current), change.After)) throw InvalidManifest();
                File.Delete(current);
            }
        }
    }

    private static string ResolveFile(string root, string relative, bool allowManifest)
    {
        if (string.IsNullOrEmpty(relative) || Path.IsPathRooted(relative) || relative.IndexOf('/') >= 0) throw InvalidManifest();
        string[] parts = relative.Split(Path.DirectorySeparatorChar);
        foreach (string part in parts)
            if (part.Length == 0 || part.EndsWith(".", StringComparison.Ordinal) || part.EndsWith(" ", StringComparison.Ordinal) ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw InvalidManifest();
        string first = parts[0];
        if ((!allowManifest && first.Equals(Manifest, StringComparison.OrdinalIgnoreCase)) || first.Equals("UserData", StringComparison.OrdinalIgnoreCase) ||
            first.Equals("portable.txt", StringComparison.OrdinalIgnoreCase) || first.Equals(".apeiform", StringComparison.OrdinalIgnoreCase) ||
            first.Equals("assets", StringComparison.OrdinalIgnoreCase) || first.Equals("canvases", StringComparison.OrdinalIgnoreCase) ||
            first.Equals("project.apeiform", StringComparison.OrdinalIgnoreCase)) throw InvalidManifest();
        string absolute = Path.GetFullPath(Path.Combine(root, relative));
        string prefix = root + Path.DirectorySeparatorChar;
        if (!absolute.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || absolute.Substring(prefix.Length) != relative) throw InvalidManifest();
        return absolute;
    }

    private static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static void CheckPath(string path)
    {
        for (string current = path; current != null; current = Path.GetDirectoryName(current))
        {
            FileAttributes? attributes = Attributes(current);
            if (attributes.HasValue && (attributes.Value & FileAttributes.ReparsePoint) != 0)
                throw Problem("安装路径包含 Windows 链接或目录联接。", "The installation path contains a Windows link or junction.");
        }
    }

    private static void CheckRunning(string target)
    {
        string application = Path.Combine(target, "Apeiform.exe");
        foreach (var process in Process.GetProcessesByName("Apeiform"))
        {
            using (process)
            {
                string executable;
                try { executable = process.MainModule.FileName; }
                catch (System.ComponentModel.Win32Exception) { continue; }
                catch (InvalidOperationException) { continue; }
                if (string.Equals(application, executable, StringComparison.OrdinalIgnoreCase))
                    throw Problem("请先从托盘菜单完全退出此目录中的 Apeiform，再重试。", "Exit Apeiform from its tray menu before upgrading this installation.");
            }
        }
    }

    private static void WriteMarker(string path, string value)
    {
        string temporary = path + ".tmp";
        byte[] data = Encoding.UTF8.GetBytes(value);
        using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(data, 0, data.Length);
            file.Flush(true);
        }
        File.Move(temporary, path);
    }

    private static void TryClean(string path)
    {
        try { DeleteWork(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void DeleteWork(string path)
    {
        CheckPath(path);
        foreach (string child in Directory.GetFileSystemEntries(path))
        {
            string name = Path.GetFileName(child);
            if (name == Commit || name == Owner) continue;
            DeleteWorkEntry(child);
        }
        DeleteWorkEntry(Path.Combine(path, Commit));
        DeleteWorkEntry(Path.Combine(path, Owner));
        Directory.Delete(path);
    }

    private static void DeleteWorkEntry(string path)
    {
        CheckPath(path);
        if (Directory.Exists(path))
        {
            foreach (string child in Directory.GetFileSystemEntries(path)) DeleteWorkEntry(child);
            Directory.Delete(path);
        }
        else File.Delete(path);
    }

    private static bool IsHash(string value)
    {
        if (value.Length != 64) return false;
        foreach (char character in value) if (!Uri.IsHexDigit(character)) return false;
        return true;
    }

    private static bool SameHash(string first, string second) { return string.Equals(first, second, StringComparison.OrdinalIgnoreCase); }
    private static string Hex(byte[] bytes) { return BitConverter.ToString(bytes).Replace("-", string.Empty); }

    private static string Hash(string path)
    {
        using (var digest = SHA256.Create())
        using (var file = File.OpenRead(path)) return Hex(digest.ComputeHash(file));
    }

    private static void Report(Action<string> progress, string chinese, string english)
    {
        if (progress != null) progress(Setup.Text(chinese, english));
    }

    private static IOException Problem(string chinese, string english) { return new IOException(Setup.Text(chinese, english)); }
    private static IOException InvalidManifest() { return Problem("Apeiform 安装清单或缓存无法核验。", "An Apeiform installation manifest or recovery file could not be verified."); }

    private sealed class Change
    {
        internal Change(string path, string before, string after) { Path = path; Before = before; After = after; }
        internal readonly string Path;
        internal readonly string Before;
        internal readonly string After;
    }
}
