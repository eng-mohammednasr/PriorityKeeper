# PriorityKeeper

**PriorityKeeper** is a lightweight Windows desktop utility (WPF / .NET 10) that keeps your CPU process priorities persistent, automatically activates Game Mode when your games launch, and helps diagnose & fix FPS drops, ping spikes, and packet loss.

## Features

- **Persistent Process Priority**: Set a process priority (`RealTime`, `High`, `AboveNormal`, `Normal`, `BelowNormal`, `Idle`) once and PriorityKeeper automatically reapplies it every time you close and reopen that program.
- **Type-Ahead Quick Jump**: Click any process or rule list and press the first letter(s) of a program's name to jump straight to it.
- **Game Profiles (Auto Game Mode)**:
  - Pick any game from running processes or browse `.exe`.
  - Automatically boosts the game's CPU priority, sets Windows Network QoS (`DSCP 46`), switches to High Performance power plan, enables `0.5ms` high timer resolution, and throttles browsers, launchers, updaters, and heavy background CPU apps (`>= 6% CPU`).
  - Automatically restores all priorities, power plan, and resolution when you close the game.
- **FPS Drop Doctor**: Real-time CPU, RAM, and Power Plan monitor with spike history logging and one-click optimization.
- **Ping & Packet Loss Doctor**: Live ping, jitter, packet loss %, and bandwidth monitor, active TCP connection viewer, and one-click DNS flush / `NetworkThrottlingIndex` / TCP auto-tuning fixes.
- **Gaming & True Stretched**: Switch to supported 4:3 / custom stretched resolutions (with automatic native restore on game exit), disable mouse acceleration, disable Game DVR, and apply `Win32PrioritySeparation (0x26)` & GPU scheduling tweaks.
- **System Tray & Windows Startup**: Runs quietly in the background and can start minimized with Windows.

## Download & Run (Standalone)

1. Go to the **Releases** page on GitHub and download `PriorityKeeper-v1.0-win-x64.zip`.
2. Extract the ZIP anywhere and run `PriorityKeeper.exe` (no `.NET` installation required).
3. *(Recommended for games & system tweaks)* Click **Restart as Admin** in the top bar.

## Build from Source

Requires [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) on Windows:

```powershell
dotnet publish PriorityKeeper.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o ./Release
```

## License

MIT License — see [LICENSE](LICENSE).
