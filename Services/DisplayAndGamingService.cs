using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace PriorityKeeper.Services;

public class DisplayModeOption
{
    public int Width { get; set; }
    public int Height { get; set; }
    public int RefreshRate { get; set; }
    public string Label => $"{Width} x {Height} @ {RefreshRate} Hz" + (IsCommonStretched ? "  (Stretched)" : string.Empty);
    public bool IsCommonStretched =>
        (Width == 1440 && Height == 1080) ||
        (Width == 1280 && Height == 960) ||
        (Width == 1280 && Height == 1024) ||
        (Width == 1024 && Height == 768) ||
        (Width == 1680 && Height == 1050) ||
        (Width == 1600 && Height == 900);
}

public static class DisplayAndGamingService
{
    private const int ENUM_CURRENT_SETTINGS = -1;
    private const int CDS_UPDATEREGISTRY = 0x01;
    private const int CDS_TEST = 0x02;
    private const int DISP_CHANGE_SUCCESSFUL = 0;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct DEVMODE
    {
        private const int CCHDEVICENAME = 32;
        private const int CCHFORMNAME = 32;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CCHDEVICENAME)]
        public string dmDeviceName;
        public short dmSpecVersion;
        public short dmDriverVersion;
        public short dmSize;
        public short dmDriverExtra;
        public int dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public int dmDisplayOrientation;
        public int dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CCHFORMNAME)]
        public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel;
        public int dmPelsWidth;
        public int dmPelsHeight;
        public int dmDisplayFlags;
        public int dmDisplayFrequency;
        public int dmICMMethod;
        public int dmICMIntent;
        public int dmMediaType;
        public int dmDitherType;
        public int dmReserved1;
        public int dmReserved2;
        public int dmPanningWidth;
        public int dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool EnumDisplaySettings(string? deviceName, int modeNum, ref DEVMODE devMode);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern int ChangeDisplaySettings(ref DEVMODE devMode, int flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, int[] pvParam, uint fWinIni);

    [DllImport("ntdll.dll", SetLastError = true)]
    private static extern int NtSetTimerResolution(uint desiredResolution, bool setResolution, out uint currentResolution);

    public static DisplayModeOption GetCurrentDisplayMode()
    {
        var dm = new DEVMODE { dmSize = (short)Marshal.SizeOf<DEVMODE>() };
        if (EnumDisplaySettings(null, ENUM_CURRENT_SETTINGS, ref dm))
        {
            return new DisplayModeOption
            {
                Width = dm.dmPelsWidth,
                Height = dm.dmPelsHeight,
                RefreshRate = dm.dmDisplayFrequency
            };
        }
        return new DisplayModeOption { Width = 1920, Height = 1080, RefreshRate = 60 };
    }

    public static List<DisplayModeOption> GetSupportedDisplayModes()
    {
        var modes = new Dictionary<(int W, int H), DisplayModeOption>();
        var dm = new DEVMODE { dmSize = (short)Marshal.SizeOf<DEVMODE>() };
        int i = 0;

        while (EnumDisplaySettings(null, i++, ref dm))
        {
            if (dm.dmPelsWidth < 800 || dm.dmPelsHeight < 600 || dm.dmBitsPerPel < 32) continue;

            // Verify Windows actually supports this exact mode on the current monitor
            dm.dmFields = 0x00080000 | 0x00100000 | 0x00400000;
            if (ChangeDisplaySettings(ref dm, CDS_TEST) != DISP_CHANGE_SUCCESSFUL) continue;

            var key = (dm.dmPelsWidth, dm.dmPelsHeight);
            if (!modes.TryGetValue(key, out var existing) || dm.dmDisplayFrequency > existing.RefreshRate)
            {
                modes[key] = new DisplayModeOption
                {
                    Width = dm.dmPelsWidth,
                    Height = dm.dmPelsHeight,
                    RefreshRate = dm.dmDisplayFrequency
                };
            }
        }

        return modes.Values
            .OrderByDescending(m => m.IsCommonStretched)
            .ThenByDescending(m => m.Width)
            .ThenByDescending(m => m.Height)
            .ToList();
    }

    public static bool SetDisplayResolution(int width, int height, int refreshRate, out string message)
    {
        var dm = new DEVMODE { dmSize = (short)Marshal.SizeOf<DEVMODE>() };
        if (!EnumDisplaySettings(null, ENUM_CURRENT_SETTINGS, ref dm))
        {
            message = "Could not read current display settings.";
            return false;
        }

        dm.dmPelsWidth = width;
        dm.dmPelsHeight = height;
        if (refreshRate > 0)
        {
            dm.dmDisplayFrequency = refreshRate;
            dm.dmFields = 0x00080000 | 0x00100000 | 0x00400000; // DM_PELSWIDTH | DM_PELSHEIGHT | DM_DISPLAYFREQUENCY
        }
        else
        {
            dm.dmFields = 0x00080000 | 0x00100000;
        }

        int result = ChangeDisplaySettings(ref dm, CDS_UPDATEREGISTRY);

        // If the requested refresh rate failed (code -2), retry with current/default refresh rate
        if (result != DISP_CHANGE_SUCCESSFUL && refreshRate > 0)
        {
            var fallback = new DEVMODE { dmSize = (short)Marshal.SizeOf<DEVMODE>() };
            if (EnumDisplaySettings(null, ENUM_CURRENT_SETTINGS, ref fallback))
            {
                fallback.dmPelsWidth = width;
                fallback.dmPelsHeight = height;
                fallback.dmFields = 0x00080000 | 0x00100000;
                result = ChangeDisplaySettings(ref fallback, CDS_UPDATEREGISTRY);
                dm = fallback;
            }
        }

        if (result == DISP_CHANGE_SUCCESSFUL)
        {
            message = $"Resolution changed to {width}x{height} @ {dm.dmDisplayFrequency}Hz.";
            return true;
        }

        message = $"Resolution {width}x{height} is not supported by your monitor/GPU (code {result}). Try 1024x768 on a 1366x768 screen.";
        return false;
    }

    public static void SetHighTimerResolution(bool enable)
    {
        try
        {
            // 5000 = 0.5 ms in 100-nanosecond units
            NtSetTimerResolution(5000, enable, out _);
        }
        catch { }
    }

    public static List<string> ApplyAllGamingTweaks(bool disableMouseAccel, bool disableGameDvr, bool boostGamesRegistry)
    {
        var applied = new List<string>();

        // 1. Disable Mouse Acceleration (Enhance Pointer Precision)
        if (disableMouseAccel)
        {
            try
            {
                int[] mouseParams = new int[3];
                mouseParams[0] = 0;
                mouseParams[1] = 0;
                mouseParams[2] = 0;
                SystemParametersInfo(0x0004, 0, mouseParams, 0x01 | 0x02); // SPI_SETMOUSE

                using var mouseKey = Registry.CurrentUser.OpenSubKey(@"Control Panel\Mouse", true);
                if (mouseKey != null)
                {
                    mouseKey.SetValue("MouseSpeed", "0", RegistryValueKind.String);
                    mouseKey.SetValue("MouseThreshold1", "0", RegistryValueKind.String);
                    mouseKey.SetValue("MouseThreshold2", "0", RegistryValueKind.String);
                }
                applied.Add("Disabled Mouse Acceleration (1:1 Raw)");
            }
            catch { }
        }

        // 2. Disable Game DVR / Background Recording & Enable Windows Game Mode
        if (disableGameDvr)
        {
            try
            {
                using var gameBar = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\GameBar", true);
                gameBar?.SetValue("AutoGameModeEnabled", 1, RegistryValueKind.DWord);
                gameBar?.SetValue("AllowAutoGameMode", 1, RegistryValueKind.DWord);

                using var gcs = Registry.CurrentUser.CreateSubKey(@"System\GameConfigStore", true);
                gcs?.SetValue("GameDVR_Enabled", 0, RegistryValueKind.DWord);
                gcs?.SetValue("GameDVR_FSEBehaviorMode", 2, RegistryValueKind.DWord);

                using var dvr = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\GameDVR", true);
                dvr?.SetValue("AppCaptureEnabled", 0, RegistryValueKind.DWord);

                applied.Add("Disabled Game DVR & Enabled Windows Game Mode");
            }
            catch { }
        }

        // 3. System-wide Gaming Registry Boosts (Admin)
        if (boostGamesRegistry && PriorityEngine.IsRunningAsAdmin())
        {
            try
            {
                using var gamesTask = Registry.LocalMachine.CreateSubKey(
                    @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games", true);
                if (gamesTask != null)
                {
                    gamesTask.SetValue("GPU Priority", 8, RegistryValueKind.DWord);
                    gamesTask.SetValue("Priority", 6, RegistryValueKind.DWord);
                    gamesTask.SetValue("Scheduling Category", "High", RegistryValueKind.String);
                    gamesTask.SetValue("SFIO Priority", "High", RegistryValueKind.String);
                }

                using var prioSep = Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Control\PriorityControl", true);
                prioSep?.SetValue("Win32PrioritySeparation", 0x26, RegistryValueKind.DWord);

                using var hags = Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", true);
                hags?.SetValue("HwSchMode", 2, RegistryValueKind.DWord);

                applied.Add("Applied GPU/CPU Scheduling & Win32PrioritySeparation (0x26)");
            }
            catch { }
        }
        else if (boostGamesRegistry && !PriorityEngine.IsRunningAsAdmin())
        {
            applied.Add("Run as Admin for Win32PrioritySeparation & GPU Scheduling");
        }

        return applied;
    }
}
