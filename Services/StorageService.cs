using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using PriorityKeeper.Models;

namespace PriorityKeeper.Services;

public class StorageService
{
    private readonly string _rulesPath;
    private readonly string _settingsPath;
    private readonly string _profilesPath;
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public StorageService()
    {
        string baseDir = AppContext.BaseDirectory;
        _rulesPath = Path.Combine(baseDir, "rules.json");
        _settingsPath = Path.Combine(baseDir, "settings.json");
        _profilesPath = Path.Combine(baseDir, "game_profiles.json");
    }

    public List<PriorityRule> LoadRules()
    {
        try
        {
            if (!File.Exists(_rulesPath))
            {
                return new List<PriorityRule>();
            }
            string json = File.ReadAllText(_rulesPath);
            return JsonSerializer.Deserialize<List<PriorityRule>>(json, _jsonOptions) ?? new List<PriorityRule>();
        }
        catch
        {
            return new List<PriorityRule>();
        }
    }

    public void SaveRules(IEnumerable<PriorityRule> rules)
    {
        string json = JsonSerializer.Serialize(rules, _jsonOptions);
        File.WriteAllText(_rulesPath, json);
    }

    public AppSettings LoadSettings()
    {
        try
        {
            if (!File.Exists(_settingsPath))
            {
                return new AppSettings();
            }
            string json = File.ReadAllText(_settingsPath);
            return JsonSerializer.Deserialize<AppSettings>(json, _jsonOptions) ?? new AppSettings();
        }
        catch
        {
            return new AppSettings();
        }
    }

    public void SaveSettings(AppSettings settings)
    {
        string json = JsonSerializer.Serialize(settings, _jsonOptions);
        File.WriteAllText(_settingsPath, json);
    }

    public List<GameProfile> LoadGameProfiles()
    {
        try
        {
            if (!File.Exists(_profilesPath))
            {
                return new List<GameProfile>();
            }
            string json = File.ReadAllText(_profilesPath);
            return JsonSerializer.Deserialize<List<GameProfile>>(json, _jsonOptions) ?? new List<GameProfile>();
        }
        catch
        {
            return new List<GameProfile>();
        }
    }

    public void SaveGameProfiles(IEnumerable<GameProfile> profiles)
    {
        string json = JsonSerializer.Serialize(profiles, _jsonOptions);
        File.WriteAllText(_profilesPath, json);
    }
}
