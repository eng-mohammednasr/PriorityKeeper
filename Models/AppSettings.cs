namespace PriorityKeeper.Models;

public class AppSettings
{
    public bool StartWithWindows { get; set; } = false;
    public bool StartMinimized { get; set; } = true;
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool AutoEnforceEnabled { get; set; } = true;
    public int PollingIntervalMs { get; set; } = 1500;
    public bool AutoOptimizeWhileGaming { get; set; } = false;
    public bool AutoStretchedInGameMode { get; set; } = false;
    public int StretchedWidth { get; set; } = 1440;
    public int StretchedHeight { get; set; } = 1080;
    public int StretchedRefreshRate { get; set; } = 0;
    public bool EnableHighTimerResolution { get; set; } = true;
}
