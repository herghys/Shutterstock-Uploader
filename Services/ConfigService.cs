using System.IO;
using System.Text.Json;
using ShutterstockUploader.Models;

namespace ShutterstockUploader.Services;

public sealed class ConfigService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public string AppDataFolder { get; }
    public string ConfigFilePath { get; }

    public ConfigService()
    {
        AppDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ShutterstockUploader");
        Directory.CreateDirectory(AppDataFolder);
        ConfigFilePath = Path.Combine(AppDataFolder, "appconfig.json");
    }

    public bool ConfigExists => File.Exists(ConfigFilePath);

    public AppConfig Load()
    {
        try
        {
            if (File.Exists(ConfigFilePath))
            {
                var json = File.ReadAllText(ConfigFilePath);
                var config = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
                if (config is not null)
                    return config;
            }
        }
        catch
        {
            // Fall back to default config if file is unreadable
        }

        return new AppConfig();
    }

    public void Save(AppConfig config)
    {
        Directory.CreateDirectory(AppDataFolder);
        var json = JsonSerializer.Serialize(config, JsonOptions);
        File.WriteAllText(ConfigFilePath, json);
    }
}
