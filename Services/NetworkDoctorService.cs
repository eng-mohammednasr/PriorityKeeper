using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using PriorityKeeper.Models;

namespace PriorityKeeper.Services;

public class NetworkDoctorService
{
    private readonly Queue<(bool Success, long PingMs)> _pingWindow = new();
    private long _lastBytesReceived = -1;
    private long _lastBytesSent = -1;
    private DateTime _lastNetSampleTime = DateTime.MinValue;
    private string _activeInterfaceName = string.Empty;

    private static readonly HashSet<string> KnownBandwidthHogs = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "opera", "brave",
        "steam", "EpicGamesLauncher", "Battle.net", "EADesktop", "UbisoftConnect",
        "qbittorrent", "utorrent", "BitTorrent", "IDMan",
        "OneDrive", "Dropbox", "GoogleDriveFS", "Discord"
    };

    public string TargetHost { get; set; } = "1.1.1.1";
    public List<NetworkSpikeEntry> SpikeHistory { get; } = new();

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr pTcpTable,
        ref int dwOutBufLen,
        bool sort,
        int ipVersion,
        int tblClass,
        uint reserved = 0);

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCPROW_OWNER_PID
    {
        public uint state;
        public uint localAddr;
        public uint localPort;
        public uint remoteAddr;
        public uint remotePort;
        public int owningPid;
    }

    public async Task<NetworkHealthSnapshot> SampleAsync()
    {
        var snapshot = new NetworkHealthSnapshot
        {
            TargetHost = string.IsNullOrWhiteSpace(TargetHost) ? "1.1.1.1" : TargetHost.Trim()
        };

        // 1. Ping & Packet Loss
        bool pingOk = false;
        long pingMs = 0;
        try
        {
            using var pinger = new Ping();
            var reply = await pinger.SendPingAsync(snapshot.TargetHost, 1500);
            if (reply.Status == IPStatus.Success)
            {
                pingOk = true;
                pingMs = reply.RoundtripTime;
            }
        }
        catch
        {
            pingOk = false;
        }

        _pingWindow.Enqueue((pingOk, pingMs));
        while (_pingWindow.Count > 25)
        {
            _pingWindow.Dequeue();
        }

        var validPings = _pingWindow.Where(x => x.Success).Select(x => x.PingMs).ToList();
        int totalSamples = _pingWindow.Count;
        int lostSamples = _pingWindow.Count(x => !x.Success);

        snapshot.CurrentPingMs = pingOk ? pingMs : -1;
        snapshot.PacketLossPercent = totalSamples > 0 ? Math.Round((lostSamples * 100.0) / totalSamples, 1) : 0;
        snapshot.AveragePingMs = validPings.Count > 0 ? Math.Round(validPings.Average(), 1) : 0;

        if (validPings.Count >= 2)
        {
            double avg = validPings.Average();
            snapshot.JitterMs = Math.Round(validPings.Average(p => Math.Abs(p - avg)), 1);
        }

        // 2. Network Adapter Speed & Type (Wi-Fi vs Ethernet)
        SampleNetworkInterfaces(snapshot);

        // 3. Active TCP Connections by Process
        snapshot.ActiveNetworkApps = GetActiveNetworkProcesses();

        // 4. Diagnose & Log Spikes
        AnalyzeNetworkIssues(snapshot, pingOk, pingMs);

        return snapshot;
    }

    private void SampleNetworkInterfaces(NetworkHealthSnapshot snapshot)
    {
        try
        {
            var activeNic = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up
                         && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                         && n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                .OrderByDescending(n => n.GetIPv4Statistics().BytesReceived)
                .FirstOrDefault();

            if (activeNic != null)
            {
                _activeInterfaceName = activeNic.Name;
                snapshot.IsWifi = activeNic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
                snapshot.ConnectionType = snapshot.IsWifi
                    ? $"Wi-Fi ({activeNic.Name})"
                    : $"Ethernet ({activeNic.Name})";

                var stats = activeNic.GetIPv4Statistics();
                var now = DateTime.UtcNow;

                if (_lastBytesReceived >= 0 && (now - _lastNetSampleTime).TotalSeconds > 0.2)
                {
                    double secs = (now - _lastNetSampleTime).TotalSeconds;
                    long rxDelta = Math.Max(0, stats.BytesReceived - _lastBytesReceived);
                    long txDelta = Math.Max(0, stats.BytesSent - _lastBytesSent);

                    snapshot.DownloadMbps = Math.Round((rxDelta * 8.0) / (secs * 1_000_000.0), 2);
                    snapshot.UploadMbps = Math.Round((txDelta * 8.0) / (secs * 1_000_000.0), 2);
                }

                _lastBytesReceived = stats.BytesReceived;
                _lastBytesSent = stats.BytesSent;
                _lastNetSampleTime = now;
            }
        }
        catch { }
    }

    private static List<NetworkProcessInfo> GetActiveNetworkProcesses()
    {
        var pidCounts = new Dictionary<int, int>();
        const int AF_INET = 2;
        const int TCP_TABLE_OWNER_PID_ALL = 5;

        int buffSize = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref buffSize, true, AF_INET, TCP_TABLE_OWNER_PID_ALL);
        if (buffSize > 0)
        {
            IntPtr tcpTablePtr = Marshal.AllocHGlobal(buffSize);
            try
            {
                if (GetExtendedTcpTable(tcpTablePtr, ref buffSize, true, AF_INET, TCP_TABLE_OWNER_PID_ALL) == 0)
                {
                    int rowCount = Marshal.ReadInt32(tcpTablePtr);
                    IntPtr rowPtr = IntPtr.Add(tcpTablePtr, 4);
                    int rowSize = Marshal.SizeOf<MIB_TCPROW_OWNER_PID>();

                    for (int i = 0; i < rowCount; i++)
                    {
                        var row = Marshal.PtrToStructure<MIB_TCPROW_OWNER_PID>(rowPtr);
                        // state 5 == ESTABLISHED
                        if (row.state == 5 && row.owningPid > 4)
                        {
                            pidCounts[row.owningPid] = pidCounts.GetValueOrDefault(row.owningPid) + 1;
                        }
                        rowPtr = IntPtr.Add(rowPtr, rowSize);
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(tcpTablePtr);
            }
        }

        var result = new List<NetworkProcessInfo>();
        foreach (var kvp in pidCounts.OrderByDescending(x => x.Value).Take(25))
        {
            try
            {
                using var proc = Process.GetProcessById(kvp.Key);
                string name = proc.ProcessName;
                bool isHog = KnownBandwidthHogs.Contains(name);

                result.Add(new NetworkProcessInfo
                {
                    Pid = kvp.Key,
                    ProcessName = name,
                    ActiveConnections = kvp.Value,
                    Note = isHog ? "Potential Bandwidth Hog" : "Active"
                });
            }
            catch { }
        }

        return result
            .OrderByDescending(r => r.Note != "Active")
            .ThenByDescending(r => r.ActiveConnections)
            .Take(12)
            .ToList();
    }

    private void AnalyzeNetworkIssues(NetworkHealthSnapshot snapshot, bool pingOk, long pingMs)
    {
        if (!pingOk)
        {
            snapshot.Issues.Add(new DiagnosticIssue
            {
                Severity = "Critical",
                Title = $"Packet Loss Detected (Timeout to {snapshot.TargetHost})",
                Details = $"Current packet loss: {snapshot.PacketLossPercent}%. Your connection dropped a packet."
            });
            AddSpike("Packet Loss", $"Timed out pinging {snapshot.TargetHost} (Loss: {snapshot.PacketLossPercent}%)");
        }
        else if (snapshot.PacketLossPercent > 0)
        {
            snapshot.Issues.Add(new DiagnosticIssue
            {
                Severity = snapshot.PacketLossPercent >= 5 ? "Critical" : "Warning",
                Title = $"Intermittent Packet Loss ({snapshot.PacketLossPercent}% over recent pings)",
                Details = "Packets are dropping intermittently. Since bandwidth is low, check your router/ISP line or test your router IP."
            });
        }
        else if (pingMs >= 100)
        {
            snapshot.Issues.Add(new DiagnosticIssue
            {
                Severity = "Critical",
                Title = $"High Ping Spike: {pingMs} ms (Jitter: {snapshot.JitterMs} ms)",
                Details = "High latency or jitter causes lag/rubberbanding in online games."
            });
            AddSpike("Ping Spike", $"{pingMs} ms (DL: {snapshot.DownloadMbps} Mbps, UL: {snapshot.UploadMbps} Mbps)");
        }
        else if (snapshot.JitterMs >= 20)
        {
            snapshot.Issues.Add(new DiagnosticIssue
            {
                Severity = "Warning",
                Title = $"Unstable Ping / High Jitter ({snapshot.JitterMs} ms)",
                Details = "Your ping is fluctuating rapidly, which causes micro-lag."
            });
        }

        if (snapshot.DownloadMbps >= 5.0 || snapshot.UploadMbps >= 2.0)
        {
            var hogs = snapshot.ActiveNetworkApps.Where(a => a.Note != "Active").Select(a => a.DisplayName).ToList();
            string hogText = hogs.Count > 0 ? $"Likely apps: {string.Join(", ", hogs)}" : "Check Active Network Apps below.";
            snapshot.Issues.Add(new DiagnosticIssue
            {
                Severity = "Warning",
                Title = $"Heavy Background Bandwidth (↓ {snapshot.DownloadMbps} Mbps / ↑ {snapshot.UploadMbps} Mbps)",
                Details = $"Background downloads/uploads saturate your router and spike ping. {hogText}"
            });
        }

        if (snapshot.IsWifi)
        {
            snapshot.Issues.Add(new DiagnosticIssue
            {
                Severity = "Warning",
                Title = "Connected via Wi-Fi",
                Details = "Wi-Fi is prone to interference and packet loss. Use an Ethernet cable if possible for stable ping."
            });
        }

        if (snapshot.Issues.Count == 0)
        {
            snapshot.Issues.Add(new DiagnosticIssue
            {
                Severity = "OK",
                Title = $"Connection Stable ({pingMs} ms, 0% Loss)",
                Details = $"Jitter is low ({snapshot.JitterMs} ms) and background bandwidth is minimal."
            });
        }
    }

    private void AddSpike(string type, string details)
    {
        var last = SpikeHistory.FirstOrDefault();
        if (last != null && (DateTime.Now - last.Timestamp).TotalSeconds < 6 && last.EventType == type)
        {
            return;
        }

        SpikeHistory.Insert(0, new NetworkSpikeEntry
        {
            Timestamp = DateTime.Now,
            EventType = type,
            Details = details
        });

        if (SpikeHistory.Count > 50)
        {
            SpikeHistory.RemoveAt(SpikeHistory.Count - 1);
        }
    }

    public List<string> ApplyNetworkFixes(bool setCloudflareDns)
    {
        var results = new List<string>();

        // 1. Flush DNS
        if (RunCommand("ipconfig", "/flushdns"))
        {
            results.Add("Flushed DNS cache");
        }

        bool isAdmin = PriorityEngine.IsRunningAsAdmin();
        if (!isAdmin)
        {
            results.Add("Run as Admin for TCP/DNS/Throttling optimizations");
            return results;
        }

        // 2. Disable Windows NetworkThrottlingIndex
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", true);
            if (key != null)
            {
                key.SetValue("NetworkThrottlingIndex", unchecked((int)0xFFFFFFFF), RegistryValueKind.DWord);
                results.Add("Disabled Windows Network Throttling");
            }
        }
        catch { }

        // 3. Ensure TCP Auto-Tuning is normal
        if (RunCommand("netsh", "int tcp set global autotuninglevel=normal"))
        {
            results.Add("Set TCP autotuning to normal");
        }

        // 4. Optional Fast Gaming DNS (1.1.1.1 / 1.0.0.1)
        if (setCloudflareDns && !string.IsNullOrEmpty(_activeInterfaceName))
        {
            if (RunCommand("netsh", $"interface ip set dns name=\"{_activeInterfaceName}\" static 1.1.1.1"))
            {
                RunCommand("netsh", $"interface ip add dns name=\"{_activeInterfaceName}\" 1.0.0.1 index=2");
                results.Add($"Set DNS to 1.1.1.1 on {_activeInterfaceName}");
            }
        }

        return results;
    }

    private static bool RunCommand(string file, string args)
    {
        try
        {
            var psi = new ProcessStartInfo(file, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(3000);
            return p?.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
