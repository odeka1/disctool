using System.Text;
using System.Text.Json;

namespace ToolDisc;

public sealed record AppSettings(
    bool AutoEnroll = true,
    bool IncludeGameQuests = true,
    bool SaveTokenHistory = true,
    bool MinimizeToTray = false);

/// <summary>
/// Persists UI preferences locally in %LocalAppData%\ToolDisc\settings.json.
/// </summary>
public sealed class AppSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _filePath;

    public string FilePath => _filePath;

    public AppSettingsStore(string? customFilePath = null)
    {
        _filePath = customFilePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ToolDisc",
            "settings.json");
    }

    public AppSettings Load()
    {
        if (!File.Exists(_filePath))
            return new AppSettings();

        try
        {
            string json = File.ReadAllText(_filePath, Encoding.UTF8);
            return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
        }
        catch
        {
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        try
        {
            string? dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json = JsonSerializer.Serialize(settings, JsonOptions);
            string tempPath = _filePath + ".tmp";
            File.WriteAllText(tempPath, json, Encoding.UTF8);
            File.Move(tempPath, _filePath, overwrite: true);
        }
        catch
        {
        }
    }
}
