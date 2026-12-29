using System.Globalization;
using System.Text.Json;

namespace Apeiform.Desktop;

internal sealed record Settings(
    string Language,
    string Theme,
    int AutoSaveSeconds,
    bool CreateEditAuxNodes = false,
    string ModelKeymap = "maya",
    string VideoPlayback = "manual",
    string? FfmpegPath = null,
    int AgentPanelWidth = 420);

internal sealed class Preferences(string dataDirectory)
{
    private readonly string path = Path.Combine(dataDirectory, "settings.json");
    public Settings Value { get; private set; } = Load(Path.Combine(dataDirectory, "settings.json"));

    public Settings Save(Settings settings)
    {
        settings = Normalize(settings);
        if (!IsValid(settings))
            throw new ArgumentException("Choose a supported language, theme, playback mode, FFmpeg path and auto-save interval.");

        var temporary = Path.Combine(dataDirectory, $"settings-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, settings, MainWindow.Json);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
        return Value = settings;
    }

    private static Settings Load(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var saved = JsonSerializer.Deserialize<Settings>(stream, MainWindow.Json);
            if (saved is not null)
            {
                var normalized = Normalize(saved);
                if (IsValid(normalized))
                    return normalized;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        var language = CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "zh-CN" : "en";
        return new Settings(language, "dark", 30);
    }

    private static Settings Normalize(Settings settings)
    {
        var videoPlayback = string.IsNullOrWhiteSpace(settings.VideoPlayback)
            ? "manual"
            : settings.VideoPlayback.Trim().ToLowerInvariant();
        var ffmpegPath = string.IsNullOrWhiteSpace(settings.FfmpegPath)
            ? null
            : settings.FfmpegPath.Trim();
        if (ffmpegPath is not null && !ffmpegPath.Any(char.IsControl) && Path.IsPathFullyQualified(ffmpegPath))
            ffmpegPath = Path.GetFullPath(ffmpegPath);
        var agentPanelWidth = settings.AgentPanelWidth <= 0
            ? 420
            : Math.Clamp(settings.AgentPanelWidth, 340, 720);
        return settings with { VideoPlayback = videoPlayback, FfmpegPath = ffmpegPath, AgentPanelWidth = agentPanelWidth };
    }

    private static bool IsValid(Settings settings) =>
        settings.Language is "zh-CN" or "en" && settings.Theme is "dark" or "light" &&
        (settings.AutoSaveSeconds == 0 || settings.AutoSaveSeconds is >= 5 and <= 3600) &&
        settings.ModelKeymap is "maya" or "max" or "blender" &&
        settings.VideoPlayback is "manual" or "hover" &&
        settings.AgentPanelWidth is >= 340 and <= 720 &&
        (settings.FfmpegPath is null || (!settings.FfmpegPath.Any(char.IsControl) &&
            Path.IsPathFullyQualified(settings.FfmpegPath) &&
            string.Equals(Path.GetFileName(settings.FfmpegPath), "ffmpeg.exe", StringComparison.OrdinalIgnoreCase)));
}
