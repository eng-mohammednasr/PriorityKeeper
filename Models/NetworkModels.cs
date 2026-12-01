namespace PriorityKeeper.Models;

public class NetworkHealthSnapshot
{
    public long CurrentPingMs { get; set; }
    public double AveragePingMs { get; set; }
    public double JitterMs { get; set; }
    public double PacketLossPercent { get; set; }
    public double DownloadMbps { get; set; }
    public double UploadMbps { get; set; }
    public string ConnectionType { get; set; } = "Unknown";
    public bool IsWifi { get; set; }
    public string TargetHost { get; set; } = "1.1.1.1";
    public List<DiagnosticIssue> Issues { get; set; } = new();
    public List<NetworkProcessInfo> ActiveNetworkApps { get; set; } = new();
}

public class NetworkProcessInfo
{
    public int Pid { get; set; }
    public string ProcessName { get; set; } = string.Empty;
    public string DisplayName => $"{ProcessName}.exe";
    public int ActiveConnections { get; set; }
    public string Note { get; set; } = string.Empty;
}

public class NetworkSpikeEntry
{
    public DateTime Timestamp { get; set; }
    public string EventType { get; set; } = string.Empty;
    public string Details { get; set; } = string.Empty;
}
