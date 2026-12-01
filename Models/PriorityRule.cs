using System.Diagnostics;
using System.Text.Json.Serialization;

namespace PriorityKeeper.Models;

public class PriorityRule
{
    public string ProcessName { get; set; } = string.Empty;
    public ProcessPriorityClass TargetPriority { get; set; } = ProcessPriorityClass.Normal;
    public bool Enabled { get; set; } = true;
    public DateTime? LastApplied { get; set; }
    public int ApplyCount { get; set; }

    [JsonIgnore]
    public string DisplayName => ProcessName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
        ? ProcessName
        : $"{ProcessName}.exe";

    [JsonIgnore]
    public bool IsCurrentlyRunning { get; set; }

    [JsonIgnore]
    public bool LastAttemptAccessDenied { get; set; }

    public static string NormalizeName(string name)
    {
        var trimmed = name.Trim();
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4];
        }
        return trimmed;
    }
}
