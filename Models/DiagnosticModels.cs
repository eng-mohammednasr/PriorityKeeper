namespace PriorityKeeper.Models;

public class ProcessResourceUsage
{
    public int Pid { get; set; }
    public string ProcessName { get; set; } = string.Empty;
    public string DisplayName => $"{ProcessName}.exe";
    public double CpuPercent { get; set; }
    public double MemoryMB { get; set; }
    public string Priority { get; set; } = string.Empty;
    public bool IsForeground { get; set; }
}

public class DiagnosticIssue
{
    public string Severity { get; set; } = "Info"; // Critical, Warning, OK
    public string Title { get; set; } = string.Empty;
    public string Details { get; set; } = string.Empty;
    public string FixActionKey { get; set; } = string.Empty;
}

public class SpikeLogEntry
{
    public DateTime Timestamp { get; set; }
    public string Reason { get; set; } = string.Empty;
    public string Culprit { get; set; } = string.Empty;
    public string ActionTaken { get; set; } = string.Empty;
}

public class SystemHealthSnapshot
{
    public double TotalCpuPercent { get; set; }
    public double RamUsedPercent { get; set; }
    public double RamAvailableGB { get; set; }
    public double RamTotalGB { get; set; }
    public string PowerPlanName { get; set; } = "Unknown";
    public bool IsHighPerformancePlan { get; set; }
    public string ForegroundProcessName { get; set; } = string.Empty;
    public int ForegroundPid { get; set; }
    public List<ProcessResourceUsage> TopProcesses { get; set; } = new();
    public List<DiagnosticIssue> Issues { get; set; } = new();
}
