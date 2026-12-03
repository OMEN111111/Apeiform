using System.Globalization;
using System.Text.Json;

namespace Apeiform.Desktop;

internal sealed record Settings(string Language, string Theme, int AutoSaveSeconds, bool CreateEditAuxNodes = false, string ModelKeymap = "maya");

internal sealed class Preferences(string dataDirectory)
{
    private readonly string path = Path.Combine(dataDirectory, "settings.json");
    public Settings Value { get; private set; } = Load(Path.Combine(dataDirectory, "settings.json"));

    public Settings Save(Settings settings)
    {
        if (!IsValid(settings))
            throw new ArgumentException("Choose a supported language, theme and auto-save interval.");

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
            if (saved is not null && IsValid(saved))
                return saved;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        var language = CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "zh-CN" : "en";
        return new Settings(language, "dark", 30);
    }

    private static bool IsValid(Settings settings) =>
        settings.Language is "zh-CN" or "en" && settings.Theme is "dark" or "light" &&
        (settings.AutoSaveSeconds == 0 || settings.AutoSaveSeconds is >= 5 and <= 3600) &&
        settings.ModelKeymap is "maya" or "max" or "blender";
}
