using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TrackballRemap.Config;

public static class ConfigStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string ConfigDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TrackballRemap");

    public static string ConfigPath => Path.Combine(ConfigDirectory, "config.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                string json = File.ReadAllText(ConfigPath);
                var settings = JsonSerializer.Deserialize<AppSettings>(json, Options);
                if (settings != null)
                {
                    foreach (var profile in settings.Devices)
                        profile.EnsureLayers(); // migrate v0.1 flat configs
                    return settings;
                }
            }
        }
        catch
        {
            // Corrupt config: back it up and start fresh.
            try { File.Copy(ConfigPath, ConfigPath + ".bad", overwrite: true); } catch { }
        }
        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(ConfigDirectory);
            string json = JsonSerializer.Serialize(settings, Options);
            File.WriteAllText(ConfigPath, json);
        }
        catch
        {
            // Non-fatal: settings just won't persist this time.
        }
    }
}
