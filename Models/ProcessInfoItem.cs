using System.Diagnostics;

namespace PriorityKeeper.Models;

public class ProcessInfoItem
{
    public int Pid { get; set; }
    public string ProcessName { get; set; } = string.Empty;
    public string DisplayName => $"{ProcessName}.exe";
    public string WindowTitle { get; set; } = string.Empty;
    public ProcessPriorityClass? CurrentPriority { get; set; }
    public string PriorityText => AccessDenied
        ? "Protected (Need Admin)"
        : CurrentPriority?.ToString() ?? "Unknown";
    public double MemoryMB { get; set; }
    public bool AccessDenied { get; set; }
    public bool HasRule { get; set; }
    public ProcessPriorityClass? RulePriority { get; set; }
    public string RuleStatusText => HasRule ? $"Saved: {RulePriority}" : "-";
}
