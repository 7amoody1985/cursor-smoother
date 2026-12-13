# Cursor Smoother

Makes a low polling rate mouse look smooth on a high refresh rate monitor, on Windows.

Many wireless mice report their position only about 125 times a second (once every 8 ms). That includes the Logitech MX Master series, over both Bolt and Bluetooth. On a 144â€“240 Hz monitor, some frames get no new cursor position, and motion looks choppy. Cursor Smoother catches each mouse report and moves the cursor there in small steps about 1000 times a second, so every frame shows fresh movement.

- **Smoothest:** adds about 9 ms of lag, and motion is fully even.
- **Lower lag:** adds about 4 ms, predicts a little ahead, and can overshoot a few pixels when you stop suddenly.

There's no driver to install. It's a small tray app, and exiting it puts everything back to normal.

**Tested on a Logitech MX Master 4** with a 185 Hz monitor, running alongside Logi Options+ (gestures and button shortcuts keep working).

## Requirements
- Windows 10 or 11. Everything else is built in: .NET Framework 4.x, PowerShell 5.1 and the C# compiler that ships with Windows.
- For smoothing to kick in: **"Enhance pointer precision" off** and **pointer speed at the middle notch** (Settings > Bluetooth & devices > Mouse). With other settings Windows moves the cursor in fractions of a pixel, so Cursor Smoother steps aside rather than make movement worse.

## Download
Get the latest version from the **[Releases page](https://github.com/7amoody1985/cursor-smoother/releases/latest)**. It has two options.

**Option A: `CursorSmoother.exe` (easiest)**
- Download it and double-click. A tray icon appears.
- The .exe isn't code-signed, so Windows SmartScreen will warn you. Click "More info", then "Run anyway".
- If **Smart App Control** is on, Windows blocks unsigned .exe files outright. Use option B instead.

**Option B: script version (works with Smart App Control)**
1. Download `cursor-smoother-<version>.zip` from the release, or clone this repo, and extract it.
2. Unblock the files, or PowerShell will refuse to run the script. In PowerShell, inside the folder:
   ```powershell
   Get-ChildItem -Recurse | Unblock-File
   ```
3. Double-click **`Start Cursor Smoother.cmd`**. A tray icon appears after about a second.

   This launcher compiles the C# source in memory each time it starts, so there's no .exe to block. It's the version that was tested on the MX Master 4.

To build the .exe yourself, run `build.cmd`. It produces `out\CursorSmoother.exe`.

## Polling rates
- **About 60â€“250 Hz** (most wireless office mice, Bluetooth, 125 Hz MX Master, 250 Hz mice): smoothed. It measures the time between reports as you go and adapts. Tested with simulated 90, 125 and 250 Hz input, and on a real 125 Hz MX Master 4.
- **500 Hz and up** (gaming mice): these already update at least once per frame on a 240 Hz-or-slower screen, so smoothing isn't needed and only adds a little lag. The tray tooltip shows the detected rate and says "not needed". Turn Cursor Smoother off for those mice.

## Use it
- A tray icon shows the state: green means on, grey means off, orange means paused because a fullscreen app is in front. Hover over it to see the detected mouse rate.
- Right-click the icon for options: Smoothest or Lower lag, and Sync to screen refresh. Double-click it, or press **Ctrl+Alt+Shift+M**, to turn smoothing on or off. If another app already uses that hotkey, the menu and the startup message say so.
- **Pause in fullscreen apps** is on by default, so games are left alone. If the icon turns orange on a normal window (a maximized window can count as fullscreen, for example with an auto-hide taskbar), untick that option.
- **Start with Windows** adds a startup entry that points at the folder you ran it from. If you move the folder, turn it off and on again.
- Settings are stored in `HKCU\Software\CursorSmoother`.

## Multiple monitors
It smooths only on monitors with the same display scaling as your main monitor. On a monitor scaled differently (for example 125% next to a 100% main screen), Windows moves the cursor in fractions of a pixel, so the cursor is left to Windows there.

## How it works
- A low-level mouse hook (`WH_MOUSE_LL`) catches each real mouse move and blocks it from moving the cursor. It adds the move to a target position.
- A render thread places the cursor along the path between recent reports, about 1 report interval behind (half in Lower lag mode). It sends those steps through Windows' own input queue (`SendInput`, absolute), so they stay in order with real mouse input and no movement is lost.
- **Sync to screen refresh** (on by default): it waits for each refresh of the monitor the cursor is on (`D3DKMTWaitForVerticalBlankEvent`) and places the cursor about 2 ms before the next one, at the exact spot for the moment that frame is shown. Every frame then moves by the right amount for its time, so motion is as even as whole pixels allow. It adapts to any refresh rate. If refresh signals stop (remote desktop, some drivers), it falls back to a 1000 Hz timer by itself. Costs about 1.5 ms of extra lag; untick it in the menu to compare.
- The report interval is measured as you go, so it adapts to the mouse.

## Tests
`src/Tests.cs` has two tests:
- **Offline:** checks the smoothing math with simulated 90, 125 and 250 Hz input.
- **`--live`:** drives the real cursor on the main screen with simulated 125 and 250 Hz input and a fast 2000 px/s flick, with and without refresh sync, sampling the cursor at each real refresh. Keep your hands off the mouse and close any other running copy first; if the real mouse moves, the run is marked INVALID.

```powershell
powershell -NoProfile -STA -ExecutionPolicy RemoteSigned -File .\run-tests.ps1
powershell -NoProfile -STA -ExecutionPolicy RemoteSigned -File .\run-tests.ps1 -Mode --live
```

Sample results on a 180 Hz monitor, sampling the cursor at every real refresh (step unevenness: 0 = perfectly even; whole pixels alone give about 0.15 at 500 px/s):

| Mode | 125 Hz mouse, 560 px/s | Fast flick, 2000 px/s | Distance |
|---|---|---|---|
| Off | 46 of 153 frames didn't move, 0.66 | | exact |
| Smoothing, 1000 Hz timer | 0 frames still, 0.20 | 0.13 | up to ~2% over |
| Smoothing, synced to refresh | 0 frames still, 0.15 | 0.05-0.12 | exact |

## Known limits
- Windows running as administrator: if Windows blocks the smoothed moves over such a window, the app falls back to placing the cursor directly. Not well tested.
- With Sync to screen refresh off, the cursor can travel up to about 1-2% further than the mouse moved. When a real move arrives while one of its own moves is still being applied, Windows' position is ambiguous and the move can be counted 1-3 px too large. Synced mode sends far fewer moves, so this rarely happens (the tests land exactly).
- High polling rate mice (500 Hz and up) aren't switched off automatically. Turn the app off for them (see [Polling rates](#polling-rates)).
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

