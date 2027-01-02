using System.Text.Json;
using Apeiform.Storage;

namespace Apeiform.Backend;

/// <summary>
/// Losslessly migrates missing user data files between the installed (%LOCALAPPDATA%\Apeiform)
/// and portable (&lt;AppDir&gt;\UserData) data directories on default launches so switching mode
/// (e.g., portable.txt appearing in an existing installation directory) never silently strands
/// the user in an empty directory.
/// Never overwrites existing non-empty target files, never modifies the source directory, uses
/// SQLite VACUUM INTO (zero WAL/SHM tearing), and enforces owner-only ACLs on sensitive files.
/// </summary>
public static class LegacyDataMigrator
{
    private static readonly string[] SingleFiles =
    [
        "settings.json",
        "recent-projects.json",
        "task-projects.json",
    ];

    public static bool TryMigrateMissingData(string targetDataDirectory, string? legacyDataDirectory)
    {
        if (string.IsNullOrWhiteSpace(targetDataDirectory) || string.IsNullOrWhiteSpace(legacyDataDirectory))
            return false;

        string targetRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDataDirectory));
        string legacyRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(legacyDataDirectory));
        if (string.Equals(targetRoot, legacyRoot, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!Directory.Exists(legacyRoot) || IsReparsePoint(legacyRoot))
            return false;

        bool migratedAny = false;

        // 1. Provider accounts + queue.key (recovers missing or empty [] target, enforces owner-only ACLs).
        if (ProviderRegistry.TryMigrateLegacyProviders(targetRoot, legacyRoot))
            migratedAny = true;

        // 2. Non-secret JSON state files (settings, recent projects, task projects).
        foreach (string name in SingleFiles)
        {
            if (TryCopyFileIfMissing(Path.Combine(legacyRoot, name), Path.Combine(targetRoot, name)))
                migratedAny = true;
        }

        // 3. Agent channel SQLite registry via SQLite VACUUM INTO (WAL-folded consistent snapshot, never copies -shm, owner-only ACL).
        string legacyDb = Path.Combine(legacyRoot, "agent-registry.sqlite");
        string targetDb = Path.Combine(targetRoot, "agent-registry.sqlite");
        if (!File.Exists(targetDb) && File.Exists(legacyDb) && !IsReparsePoint(legacyDb))
        {
            if (AgentChannelRegistryStore.TryBackupDatabase(legacyDb, targetDb))
                migratedAny = true;
        }

        // 4. Managed ComfyUI working folder (only when absent in target; skips reparse points and propagates failures).
        string legacyComfy = Path.Combine(legacyRoot, "managed-comfy");
        string targetComfy = Path.Combine(targetRoot, "managed-comfy");
        if (!Directory.Exists(targetComfy) && Directory.Exists(legacyComfy) && !IsReparsePoint(legacyComfy))
        {
            if (TryCopyDirectoryTree(legacyComfy, targetComfy))
                migratedAny = true;
        }

        return migratedAny;
    }

    /// <summary>
    /// Returns true if the fallback legacy directory still contains valid provider accounts or an agent registry
    /// while the active target directory is missing them (or has only an empty accounts array).
    /// </summary>
    public static bool HasUnmigratedLegacyData(string targetDataDirectory, string? legacyDataDirectory)
    {
        if (string.IsNullOrWhiteSpace(targetDataDirectory) || string.IsNullOrWhiteSpace(legacyDataDirectory))
            return false;
        string targetRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDataDirectory));
        string legacyRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(legacyDataDirectory));
        if (string.Equals(targetRoot, legacyRoot, StringComparison.OrdinalIgnoreCase))
            return false;
        bool missingProviders = ProviderRegistry.HasValidAccountsFile(legacyRoot)
            && !ProviderRegistry.HasValidAccountsFile(targetRoot);
        bool missingAgents = File.Exists(Path.Combine(legacyRoot, "agent-registry.sqlite"))
            && !File.Exists(Path.Combine(targetRoot, "agent-registry.sqlite"));
        return missingProviders || missingAgents;
    }

    private static bool TryCopyFileIfMissing(string sourcePath, string targetPath)
    {
        try
        {
            if (File.Exists(targetPath) || !File.Exists(sourcePath) || IsReparsePoint(sourcePath))
                return false;
            var info = new FileInfo(sourcePath);
            if (info.Length > 32 * 1024 * 1024)
                return false;

            string? parent = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            string tempPath = targetPath + $".{Guid.NewGuid():N}.tmp";
            try
            {
                File.Copy(sourcePath, tempPath, overwrite: false);
                File.Move(tempPath, targetPath, overwrite: false);
                return true;
            }
            finally
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static bool TryCopyDirectoryTree(string sourceDir, string targetDir)
    {
        try
        {
            Directory.CreateDirectory(targetDir);
            foreach (string file in Directory.EnumerateFiles(sourceDir))
            {
                if (IsReparsePoint(file)) continue;
                string dest = Path.Combine(targetDir, Path.GetFileName(file));
                if (!File.Exists(dest))
                    File.Copy(file, dest, overwrite: false);
            }
            foreach (string subDir in Directory.EnumerateDirectories(sourceDir))
            {
                if (IsReparsePoint(subDir)) continue;
                string destSub = Path.Combine(targetDir, Path.GetFileName(subDir));
                if (!TryCopyDirectoryTree(subDir, destSub))
                    return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }
}
