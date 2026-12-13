# Cursor Smoother

Makes a low polling rate mouse look smooth on a high refresh rate monitor, on Windows.

Many wireless mice report their position only about 125 times a second (once every 8 ms). That includes the Logitech MX Master series, over both Bolt and Bluetooth. On a 144–240 Hz monitor, some frames get no new cursor position, and motion looks choppy. Cursor Smoother catches each mouse report and moves the cursor there in small steps about 1000 times a second, so every frame shows fresh movement.

- **Smoothest:** adds about 9 ms of lag, and motion is fully even.
- **Lower lag:** adds about 4 ms, predicts a little ahead, and can overshoot a few pixels when you stop suddenly.

There's no driver to install. It's a small tray app, and exiting it puts everything back to normal.

**Tested on a Logitech MX Master 4** with a 185 Hz monitor, running alongside Logi Options+ (gestures and button shortcuts keep working).

## Requirements
- Windows 10 or 11. Everything else is built in: .NET Framework 4.x, PowerShell 5.1 and the C# compiler that ships with Windows.
- For smoothing to kick in: **"Enhance pointer precision" off** and **pointer speed at the middle notch** (Settings > Bluetooth & devices > Mouse). With other settings Windows moves the cursor in fractions of a pixel, so Cursor Smoother steps aside rather than make movement worse.

## Run it
1. Download or clone this repo.
2. If you downloaded a ZIP, unblock the files first, or PowerShell will refuse to run the script. In PowerShell, inside the folder:
   ```powershell
   Get-ChildItem -Recurse | Unblock-File
   ```
3. Double-click **`Start Cursor Smoother.cmd`**. A tray icon appears after about a second.

The launcher compiles the C# source in memory each time it starts, so there's no .exe for Smart App Control or antivirus to block. If you prefer an .exe, run `build.cmd` to produce `out\CursorSmoother.exe`. Windows may block unsigned .exe files when Smart App Control is on.

## Use it
- A tray icon shows the state: green means on, grey means off, orange means paused because a fullscreen app is in front.
- Right-click the icon for options. Double-click it, or press **Ctrl+Alt+Shift+M**, to turn smoothing on or off. If another app already uses that hotkey, the menu and the startup message say so.
- **Pause in fullscreen apps** is on by default, so games are left alone. If the icon turns orange on a normal window (a maximized window can count as fullscreen, for example with an auto-hide taskbar), untick that option.
- **Start with Windows** adds a startup entry that points at the folder you ran it from. If you move the folder, turn it off and on again.
- Settings are stored in `HKCU\Software\CursorSmoother`.

## Multiple monitors
It smooths only on monitors with the same display scaling as your main monitor. On a monitor scaled differently (for example 125% next to a 100% main screen), Windows moves the cursor in fractions of a pixel, so the cursor is left to Windows there.

## How it works
- A low-level mouse hook (`WH_MOUSE_LL`) catches each real mouse move and blocks it from moving the cursor. It adds the move to a target position.
- A render thread places the cursor along the path between recent reports, about 1 report interval behind (half in Lower lag mode). It sends those steps through Windows' own input queue (`SendInput`, absolute), so they stay in order with real mouse input and no movement is lost.
- The report interval is measured as you go, so it adapts to the mouse.

## Tests
`src/Tests.cs` has two tests:
- **Offline:** checks the smoothing math with simulated 125 Hz input.
- **`--live`:** drives the real cursor on the main screen for a few seconds. Keep your hands off the mouse while it runs.

```powershell
powershell -NoProfile -STA -ExecutionPolicy RemoteSigned -File .\run-tests.ps1
powershell -NoProfile -STA -ExecutionPolicy RemoteSigned -File .\run-tests.ps1 -Mode --live
```

Sample results with a simulated 125 Hz mouse, sampling the cursor 185 times a second:

| Mode | Frames where the cursor didn't move | Step unevenness (0 = perfectly even) | Distance |
|---|---|---|---|
| Off | 51 of 157 | 0.69 | exact |
| Smoothest | 0 | 0.20 | exact |
| Lower lag | 0 | 0.21 | within 2 px |

## Known limits
- Windows running as administrator: if Windows blocks the smoothed moves over such a window, the app falls back to placing the cursor directly. Not well tested.
- Games that read raw mouse input aren't affected by the smoothing. Games that use the Windows cursor are, which is why it pauses in fullscreen apps by default.

## Files
- `src/Core.cs` has the smoothing math and the mouse engine.
- `src/App.cs` has the tray app.
- `src/Tests.cs` has the tests.
- `CursorSmoother.ps1` and `Start Cursor Smoother.cmd` are the launcher.
- `build.cmd` builds the optional .exe.
- `run-tests.ps1` runs the tests.

## License
MIT. See [LICENSE](LICENSE).

