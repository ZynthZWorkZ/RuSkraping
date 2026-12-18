using System;
using System.IO;
using System.Text.Json;

namespace RuSkraping;

/// <summary>
/// Stores small app preferences (currently just the selected theme) in AppData.
/// </summary>
public static class SettingsStorage
{
    private static readonly string AppDataFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "RuSkraping");

    private static readonly string SettingsFilePath = Path.Combine(AppDataFolder, "settings.json");

    private sealed class AppSettings
    {
        public string Theme { get; set; } = "Dark";
    }

    public static string LoadTheme()
    {
        try
        {
            if (!File.Exists(SettingsFilePath))
                return "Dark";

            var json = File.ReadAllText(SettingsFilePath);
            var settings = JsonSerializer.Deserialize<AppSettings>(json);
            return settings?.Theme ?? "Dark";
        }
        catch
        {
            return "Dark";
        }
    }

    public static void SaveTheme(string theme)
    {
        try
        {
            if (!Directory.Exists(AppDataFolder))
                Directory.CreateDirectory(AppDataFolder);

            var json = JsonSerializer.Serialize(new AppSettings { Theme = theme }, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(SettingsFilePath, json);
        }
        catch
        {
            // Non-critical — theme just won't persist across restarts.
        }
    }
}
