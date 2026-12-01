using System.Diagnostics;
using System.Text.Json.Serialization;

namespace PriorityKeeper.Models;

public class GameProfile
{
    public string GameProcessName { get; set; } = string.Empty;
    public ProcessPriorityClass GamePriority { get; set; } = ProcessPriorityClass.High;
    public ProcessPriorityClass BackgroundThrottlePriority { get; set; } = ProcessPriorityClass.BelowNormal;
    public bool ThrottleBrowsers { get; set; } = true;
    public bool ThrottleUpdatersAndLaunchers { get; set; } = true;
    public bool ThrottleHeavyCpuApps { get; set; } = true;
    public bool Enabled { get; set; } = true;

    [JsonIgnore]
    public string DisplayName => GameProcessName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
        ? GameProcessName
        : $"{GameProcessName}.exe";

    [JsonIgnore]
    public bool IsRunning { get; set; }
}

public class ThrottledProcessRecord
{
    public int Pid { get; set; }
    public string ProcessName { get; set; } = string.Empty;
    public string DisplayName => $"{ProcessName}.exe";
    public ProcessPriorityClass OriginalPriority { get; set; }
    public ProcessPriorityClass CurrentThrottledPriority { get; set; }
    public string Reason { get; set; } = string.Empty;
}
