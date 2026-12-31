# RoBeats Autoplayer

A Windows C# app for **2D Down** with the **Bars** note skin. It reads the visible chart, tracks taps and long notes, and sends keystrokes through Windows. The click-through overlay shows the current lane keys, holds, timing offset and playback status.

[Download the Windows app](https://github.com/Hc899-Kurumi/RoBeats-Autoplayer/raw/refs/heads/main/RoBeats-Autoplayer.exe) · [View the C# source](RoBeats-Autoplayer.cs)

Use only where automation is permitted. The executable is unsigned. You can also build it from the source below.

## Quick start

1. On Windows 10 or 11 with .NET Framework 4.8, run `RoBeats-Autoplayer.exe`. Leave its console open.
2. In RoBeats, select **2D Down** and **Bars**. Set the four note colors to match this table. If you use different keys, press **F2** with Roblox focused and match the app to your game.
3. With the chart visible and Roblox focused, press **F5**. Wait for **READY**.
4. Press **F8** to start. Press it again to stop. **Esc** pauses and **F9** quits.

| Lane from left | Default key | Note color | Hex |
| --- | --- | --- | --- |
| 1 | D | Red | `#FF0000` |
| 2 | F | Green | `#00FF00` |
| 3 | J | Blue | `#0000FF` |
| 4 | K | Purple | `#A350A2` |

During Fever the middle lanes accept either blue or green. The keys stay assigned to their physical lanes.

## Change lane keys

Press **F2** while Roblox has focus. Opening the editor pauses playback and releases held keys. Select a lane, press a single key, then choose **Save**. Reusing a key swaps the two lanes. **Reset to DFJK** restores the defaults when you save. **Cancel** discards your edits.

Both launchers read `%LOCALAPPDATA%\RoBeats-Autoplayer\keys.txt`. Changing keys here only affects the app. Set the same keys in RoBeats, return to the chart and press **F8** to resume.

## Calibration and controls

| Key | Action |
| --- | --- |
| F2 | Edit the four lane keys |
| F4 | Hide or show the overlay |
| F5 | Find the hit line automatically |
| F6, then F7 | Set the first and last lane centers manually |
| F8 | Start or stop after calibration |
| Esc | Pause and release held keys |
| F9 | Quit the app |
| `[` or `]` | Hit earlier or later by 4 pixels per press while running |

- **LINE NOT FOUND** — Hover over the center of the thin colored hit line in lane 1 and press **F6**. Move to the center of lane 4 at the same height and press **F7**. Use the stationary line, away from floating score text.
- **Early or late hits** — Recalibrate after moving or resizing the game. For consistently early hits, press `]`. For late hits, press `[`. Frame rate, capture latency and effects can affect accuracy.
- **Overlay missing** — Focus Roblox, press **F4** and make sure there is room on the left of the chart. Switching away pauses playback. Return and press **F8**.
- **Long notes cut short** — Keep the colored trails visible and leave `--taponly` off.

## Optional settings

Run these commands in PowerShell from the app folder. Preview mode prints detections without pressing lane keys. Calibrate and start as usual.

```powershell
.\RoBeats-Autoplayer.exe --preview
.\RoBeats-Autoplayer.exe --keys A,S,K,L --variationms 0
.\RoBeats-Autoplayer.exe --help
```

`--keys` overrides the saved keys for one run. The default timing variation is ±6 ms per note or chord. Set `--variationms` from 0 to 8. The default tap length is 22 ms (`--tapms`) and the starting offset is 0 pixels (`--hitoffset`).

For the PowerShell version, keep [Start-RoBeats-Autoplayer.cmd](Start-RoBeats-Autoplayer.cmd) and [RoBeats-Autoplayer.ps1](RoBeats-Autoplayer.ps1) together and run the CMD file. Use one launcher at a time.

## Build and test

From the repository folder in Windows PowerShell on 64-bit Windows, compile with the .NET Framework compiler and run the offline checks.

```powershell
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /optimize+ /target:exe /platform:anycpu /out:RoBeats-Autoplayer.exe /reference:System.Drawing.dll /reference:System.Windows.Forms.dll .\RoBeats-Autoplayer.cs
.\RoBeats-Autoplayer.exe --selftest
.\Start-RoBeats-Autoplayer.cmd -SelfTest
```

The self-tests check note detection, calibration and the Windows input structure without sending gameplay keys.
