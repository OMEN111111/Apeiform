using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Forms;

internal static class Setup
{
    [STAThread]
    private static int Main(string[] args)
    {
        bool interactive = args.Length == 0;
        try
        {
            if (!interactive && (args.Length != 2 || args[0] != "--install-to"))
                throw new ArgumentException("Usage: Setup.exe --install-to <empty directory>");

            string target = interactive ? SelectDirectory() : args[1];
            if (target == null) return 2;
            Install(target);
            if (interactive)
                MessageBox.Show("Installed Apeiform. Open Apeiform.exe in:\n" + target,
                    "Apeiform Setup", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }
        catch (Exception ex)
        {
            if (interactive)
                MessageBox.Show(ex.Message, "Apeiform Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
            else
                Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static string SelectDirectory()
    {
        Application.EnableVisualStyles();
        string suggested = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "Apeiform");
        DialogResult choice = MessageBox.Show(
            "Install Apeiform in this directory?\n\n" + suggested + "\n\nSelect No to choose a different location.",
            "Apeiform Setup", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
        if (choice == DialogResult.Yes) return suggested;
        if (choice == DialogResult.Cancel) return null;

        using (var dialog = new FolderBrowserDialog())
        {
            dialog.Description = "Choose an empty directory for Apeiform.";
            return dialog.ShowDialog() == DialogResult.OK ? dialog.SelectedPath : null;
        }
    }

    private static void Install(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
            throw new ArgumentException("Choose an absolute installation directory.");
        string target = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        var targetInfo = new DirectoryInfo(target);
        if (targetInfo.Parent == null || target.Length <= Path.GetPathRoot(target).Length)
            throw new IOException("Choose a subdirectory. A drive root cannot be an installation directory.");
        CheckAncestors(targetInfo);
        RequireEmptyTarget(target);

        string parent = targetInfo.Parent.FullName;
        Directory.CreateDirectory(parent);
        string stage = Path.Combine(parent, ".apeiform-setup-" + Guid.NewGuid().ToString("N"));
        var installed = new List<string>();
        Directory.CreateDirectory(stage);
        try
        {
            Extract(stage, installed);
            RequireEmptyTarget(target);
            if (Directory.Exists(target)) Directory.Delete(target);
            Directory.Move(stage, target);
        }
        finally
        {
            if (Directory.Exists(stage))
            {
                CheckAncestors(new DirectoryInfo(stage));
                if (Path.GetDirectoryName(stage) != parent || !Path.GetFileName(stage).StartsWith(".apeiform-setup-", StringComparison.Ordinal))
                    throw new IOException("The temporary installation directory could not be verified.");
                foreach (string file in installed)
                    if (File.Exists(file)) File.Delete(file);
                RemoveEmptyTree(stage);
            }
        }
    }

    private static void CheckAncestors(DirectoryInfo directory)
    {
        for (DirectoryInfo current = directory; current != null; current = current.Parent)
            if ((current.Exists || File.Exists(current.FullName)) &&
                (File.GetAttributes(current.FullName) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The installation path contains a Windows link or junction.");
    }

    private static void RequireEmptyTarget(string target)
    {
        if (File.Exists(target) || (Directory.Exists(target) && Directory.GetFileSystemEntries(target).Length != 0))
            throw new IOException("Choose a new or empty directory. Uninstall a previous copy before replacing it.");
    }

    private static void Extract(string stage, List<string> installed)
    {
        string prefix = stage + Path.DirectorySeparatorChar;
        var manifest = new List<string>();
        using (Stream payload = Assembly.GetExecutingAssembly().GetManifestResourceStream("Apeiform.Payload"))
        using (var archive = new ZipArchive(payload, ZipArchiveMode.Read))
        using (SHA256 digest = SHA256.Create())
        {
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                if (entry.Name.Length == 0) continue;
                string relativePath = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                if (Path.IsPathRooted(relativePath) || relativePath.IndexOf(':') >= 0)
                    throw new InvalidDataException("The installation package contains an invalid file path.");
                string file = Path.GetFullPath(Path.Combine(stage, relativePath));
                if (!file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(file.Substring(prefix.Length), relativePath, StringComparison.Ordinal))
                    throw new InvalidDataException("The installation package contains an invalid file path.");
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                using (var output = new FileStream(file, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                {
                    installed.Add(file);
                    using (Stream input = entry.Open()) input.CopyTo(output);
                    output.Position = 0;
                    string hex = BitConverter.ToString(digest.ComputeHash(output)).Replace("-", string.Empty);
                    manifest.Add(hex + "\t" + relativePath);
                }
            }
        }
        if (!File.Exists(Path.Combine(stage, "Apeiform.exe")))
            throw new InvalidDataException("The installation package is missing Apeiform.exe.");
        string manifestPath = Path.Combine(stage, ".apeiform-install.sha256");
        installed.Add(manifestPath);
        File.WriteAllLines(manifestPath, manifest, new UTF8Encoding(true));
    }

    private static void RemoveEmptyTree(string folder)
    {
        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) return;
        foreach (string directory in Directory.GetDirectories(folder)) RemoveEmptyTree(directory);
        if (Directory.GetFileSystemEntries(folder).Length == 0) Directory.Delete(folder);
    }
}
