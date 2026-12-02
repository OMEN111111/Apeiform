using System.Text.Json;
using Apeiform.Contracts;

namespace Apeiform.Backend;

internal sealed class RecentProjects(string dataDirectory)
{
    private const int MaximumItems = 20;
    private const int MaximumFileBytes = 1 * 1024 * 1024;
    private readonly string _file = Path.Combine(dataDirectory, "recent-projects.json");

    internal RecentProject[] Read()
    {
        try
        {
            using var file = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length > MaximumFileBytes) throw new JsonException("The recent projects file is too large.");
            RecentProject[]? items = JsonSerializer.Deserialize<RecentProject[]>(file, PipeProtocol.Json);
            if (items is null || items.Length > MaximumItems || items.Any(item => item is null
                || string.IsNullOrWhiteSpace(item.ManifestPath) || string.IsNullOrWhiteSpace(item.Name)))
                throw new JsonException("The recent project list is invalid.");
            return items;
        }
        catch (FileNotFoundException)
        {
            return [];
        }
        catch (JsonException)
        {
            throw new BackendException("recents-invalid", "The recent project list could not be read. Open the project file directly.");
        }
    }

    internal void Record(ProjectSnapshot project)
    {
        var latest = new RecentProject(project.ManifestPath, project.Name, DateTimeOffset.UtcNow);
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        RecentProject[] recents = Read()
            .Where(item => !string.Equals(item.ManifestPath, latest.ManifestPath, comparison))
            .Prepend(latest).Take(MaximumItems).ToArray();
        string temporary = Path.Combine(dataDirectory, $"recent-projects-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, recents, PipeProtocol.Json);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, _file, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
