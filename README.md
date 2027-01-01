<p align="center">
  <img src="WindowHandler.ico" width="120" alt="WindowHandler icon">
</p>

# WindowHandler

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4)](WindowHandler.csproj)
[![Platform: Windows x64](https://img.shields.io/badge/Platform-Windows%20x64-0078D4)](WindowHandler.csproj)
[![License: MIT](https://img.shields.io/badge/License-MIT-green)](LICENSE)

A lightweight Windows system-tray utility for snapping, resizing, toggling always-on-top or click-through mode, adjusting window opacity via global numpad hotkeys, and automatically applying rules from a JSON file.

## Features

| Feature                      | Details                                                                                                                                                                    |
|------------------------------|----------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| **Global numpad hotkeys**    | Registers `Ctrl+Numpad` and `Ctrl+Alt+Numpad` shortcuts on a message-only `HWND_MESSAGE` window with `MOD_NOREPEAT`.                                                      |
| **DWM-aware snapping**       | Compensates for invisible DWM frame insets (`DWMWA_EXTENDED_FRAME_BOUNDS`) across monitors and Per-Monitor V2 DPI scaling, restoring maximized/minimized windows asynchronously (`ShowWindowAsync`) and re-applying size/alignment after resize or monitor changes. |
| **Non-blocking hold-to-scale**| Holding `Ctrl+Numpad0–9` for 500 ms on a resizable window snaps it to `2/3` of the preset ratio without blocking the UI thread (releasing `Ctrl` or the hotkey cancels into a normal snap). |
| **Always-on-top & click-through** | Pins windows topmost with an orange DWM border, or makes them click-through (`WS_EX_LAYERED \| WS_EX_TRANSPARENT` + verified/reasserted `WS_EX_TOPMOST`) with a green border while preserving prior state and stripping controller-added `WS_EX_LAYERED` at `100%` opacity. |
| **Window transparency**      | Adjusts opacity (`10%–100%`) via `LWA_ALPHA`, skipping layered windows that use color keying, lack alpha mode, or cannot be queried (e.g., `UpdateLayeredWindow`), and stripping controller-added `WS_EX_LAYERED` when returning to `100%` outside click-through. |
| **Automatic JSON rules**     | Applies configured actions at most once per visible, non-minimized, uncloaked window instance (`hWnd` + PID), re-evaluating unmatched windows when their title changes, debounced by 25 ms, rejecting rules with any invalid action atomically, awaiting async window transitions, pausing transitions/retries up to 30 s while cloaked, retrying transient failures up to 10 total attempts every 50 ms — timed-out restores capped at 2 attempts — and clearing closed windows immediately via `SetWinEventHook` / `EVENT_OBJECT_DESTROY`. |
| **Single instance & elevation** | Enforces one instance per executable name via a case-insensitive `Local\` mutex and requests administrator elevation so elevated windows can be controlled. |

## Requirements

- **Windows x64** (Windows 11+ for `DWMWA_BORDER_COLOR` border highlights; ignored gracefully on older versions).
- **.NET 10.0 SDK** — only required when [building from source](#build--test).

## Hotkeys

All hotkeys apply to the active foreground window (except disabling always-on-top / click-through, which targets the tracked window under the cursor — walking past system, cloaked, click-through, untitled tool, non-activatable non-app, and zero-opacity layered overlays — or falls back to the most recently tracked visible, non-minimized, uncloaked one).

| Hotkey                 | Handler name            | Action                                                                           |
|------------------------|-------------------------|----------------------------------------------------------------------------------|
| `Ctrl+Numpad0`         | `NumpadCtrl0`           | Full work area (`1.0 × 1.0`, centered); hold for `2/3` scale                     |
| `Ctrl+Numpad1`         | `NumpadCtrl1`           | Bottom-left (`0.5 × 0.5`); hold for `2/3` scale                                  |
| `Ctrl+Numpad2`         | `NumpadCtrl2`           | Bottom half (`1.0 × 0.5`); hold for `2/3` scale                                  |
| `Ctrl+Numpad3`         | `NumpadCtrl3`           | Bottom-right (`0.5 × 0.5`); hold for `2/3` scale                                 |
| `Ctrl+Numpad4`         | `NumpadCtrl4`           | Left half (`0.5 × 1.0`); hold for `2/3` scale                                    |
| `Ctrl+Numpad5`         | `NumpadCtrl5`           | Center (`0.5 × 0.5`); hold for `2/3` scale                                       |
| `Ctrl+Numpad6`         | `NumpadCtrl6`           | Right half (`0.5 × 1.0`); hold for `2/3` scale                                   |
| `Ctrl+Numpad7`         | `NumpadCtrl7`           | Top-left (`0.5 × 0.5`); hold for `2/3` scale                                     |
| `Ctrl+Numpad8`         | `NumpadCtrl8`           | Top half (`1.0 × 0.5`); hold for `2/3` scale                                     |
| `Ctrl+Numpad9`         | `NumpadCtrl9`           | Top-right (`0.5 × 0.5`); hold for `2/3` scale                                    |
| `Ctrl+Numpad*`         | `NumpadCtrlMult`        | Center without resizing                                                          |
| `Ctrl+Numpad/`         | `NumpadCtrlDiv`         | Resize to `3/4` (`0.75 × 0.75`) and center                                       |
| `Ctrl+Numpad.`         | `NumpadCtrlDot`         | Toggle maximize / restore (when `WS_MAXIMIZEBOX` is set)                         |
| `Ctrl+Numpad+`         | `NumpadCtrlAdd`         | Enable always-on-top (orange DWM border)                                         |
| `Ctrl+Alt+Numpad+`     | `NumpadCtrlAltAdd`      | Disable always-on-top                                                            |
| `Ctrl+Numpad-`         | `NumpadCtrlSub`         | Enable click-through (topmost + green DWM border)                                |
| `Ctrl+Alt+Numpad-`     | `NumpadCtrlAltSub`      | Disable click-through (restores prior topmost / on-top tracking)                 |
| `Ctrl+Alt+Numpad0`     | `NumpadCtrlAlt0`        | Set opacity to `100%` (`alpha = 255`)                                            |
| `Ctrl+Alt+Numpad1–9`   | `NumpadCtrlAlt1–9`      | Set opacity to `10%–90%` (`alpha = 26, 51, 77, 102, 128, 153, 179, 204, 230`)    |
| *(JSON rules only)*    | `NumpadCtrl0Hold–9Hold` | Direct `2/3`-scaled snap matching the `Ctrl+Numpad0–9` hold size and alignment   |

## Automatic Rules (`.json`)

At startup, WindowHandler loads `<ExeName>.json` (by default `WindowHandler.json`) from the executable directory. The file is excluded from single-file bundling so it can be edited next to the binary.

The configuration is a top-level JSON array of rules (`//` comments and trailing commas are supported; unknown and duplicate properties are rejected):

```json
[
  {
    "classRegex": "^(?:CabinetWClass|CASCADIA_HOSTING_WINDOW_CLASS|ConsoleWindowClass|mintty|PuTTY)$",
    "actions": [
      "NumpadCtrl5"
    ]
  },
  {
    "title": "Gemini",
    "class": "Chrome_WidgetWin_1",
    "actions": [
      "NumpadCtrlDiv"
    ]
  }
]
```

- JSON property names are case-insensitive, whereas matching and action handler names are **case-sensitive** by default (`Ordinal` for `title`, `class`, and action names; standard .NET `Regex` — use `(?i)` in a pattern for case-insensitive matching).
- Each rule accepts `title` (exact match), `titleRegex`, `class` (exact match), and/or `classRegex` (cannot combine `title` with `titleRegex` or `class` with `classRegex`), plus a non-empty `actions` array of handler names.
- Remember to escape backslashes in JSON strings (e.g., `"\\s+"` for `\s+`).
- Regex evaluation uses a 100 ms match timeout to prevent pathological patterns from stalling the UI thread.
- A missing configuration file is ignored without error (treated as an empty rule list). I/O errors, JSON errors, a `null` root, unknown properties, duplicate properties, empty/invalid rules, invalid regexes, and `null`/whitespace/unknown actions are reported via message boxes. Any rule containing an invalid action is rejected atomically.
- Rules run at most once per visible, non-minimized, uncloaked window instance (`hWnd` + PID). Windows that do not match yet are re-evaluated after a 25 ms debounce only when their title changes; asynchronous restore/maximize transitions are awaited without consuming retry attempts (pausing timeouts and retries up to 30 s while temporarily cloaked), transiently failing actions allow up to 10 total attempts at 50 ms intervals (timed-out 1000 ms restores are capped at 2 attempts, after which remaining actions run with restore-snap suppressed), and `SetWinEventHook` (`EVENT_OBJECT_DESTROY`) clears state immediately on window close (even on same-PID handle reuse).

## Notes

- **Elevation**: `app.manifest` sets `requireAdministrator` so Windows UIPI allows managing elevated windows (terminals, Task Manager, etc.).
- **Tray icon**: Displays a hotkey summary tooltip and intentionally provides no exit menu item; stop the process via Task Manager if needed.
- **No-exit restore**: Tracked always-on-top / click-through windows are intentionally left in their current state if the process exits.
- **Single-instance**: Keyed case-insensitively by executable name (`Local\<exename>`), matching the paired `<ExeName>.json` file name.

## Auto-start at login (elevated)

Because `app.manifest` requests `requireAdministrator`, placing a shortcut in `shell:startup` triggers a UAC prompt on every login. Use **Task Scheduler** instead to start WindowHandler elevated without a UAC prompt (keep `WindowHandler.json` beside `WindowHandler.exe`).

### PowerShell (run as Administrator)

```powershell
$exe = "C:\Path\To\WindowHandler.exe" # Adjust path (or renamed exe)
$user = "$env:USERDOMAIN\$env:USERNAME"

$action    = New-ScheduledTaskAction -Execute $exe -WorkingDirectory (Split-Path $exe)
$trigger   = New-ScheduledTaskTrigger -AtLogOn -User $user
$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest
$settings  = New-ScheduledTaskSettingsSet `
  -AllowStartIfOnBatteries `
  -DontStopIfGoingOnBatteries `
  -ExecutionTimeLimit ([TimeSpan]::Zero) `
  -MultipleInstances IgnoreNew

Register-ScheduledTask -TaskName "WindowHandler" -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force
```

To remove it later:

```powershell
Unregister-ScheduledTask -TaskName "WindowHandler" -Confirm:$false
```

### Task Scheduler GUI (`taskschd.msc`)

1. **Create Task** → name it `WindowHandler`, select **Run only when user is logged on**, and check **Run with highest privileges**.
2. **Triggers** → **New** → Begin the task: **At log on** (for your user).
3. **Actions** → **New** → **Start a program** → select `WindowHandler.exe` (and set **Start in** to its folder).
4. **Conditions** → uncheck **Start the task only if the computer is on AC power** (and **Stop if the computer switches to battery power**) on laptops.
5. **Settings** → uncheck **Stop the task if it runs longer than** (otherwise Task Scheduler terminates it after 3 days by default).

## Build & Test

```powershell
# Debug build (generates PDB symbols)
dotnet build WindowHandler.csproj -c Debug

# Release build (auto-publishes a compressed, single-file self-contained exe to bin\Release\net10.0-windows\publish\, or <OutDir>\publish\ when -o is specified)
dotnet build WindowHandler.csproj -c Release

# Release build without auto-publishing
dotnet build WindowHandler.csproj -c Release -p:_SkipAutoPublish=true

# Run unit tests (or build everything via WindowHandler.slnx)
dotnet test WindowHandler.slnx
```

## Project layout

```text
├── WindowHandler.slnx          ← solution grouping the app and unit test project
├── Program.cs                  ← entry point, Per-Monitor V2 DPI setup & single-instance mutex
├── WindowHandlerContext.cs     ← tray icon, hotkey bindings, `EVENT_OBJECT_DESTROY` hook, timer & JSON rules
├── WindowController.cs         ← core constants, state fields, lifecycle & async transition queries
├── WindowController.Snap.cs    ← snapping, maximize/restore, non-blocking hold & polling
├── WindowController.Effects.cs ← opacity, always-on-top, click-through & tracked window refresh
├── WindowController.Win32.cs   ← static Win32 inspection, DWM/monitor geometry, style & map helpers
├── WindowRules.cs              ← source-generated .json rule loader & window selector matcher
├── HotkeyWindow.cs             ← message-only HWND_MESSAGE window receiving WM_HOTKEY
├── NativeMethods.cs            ← Win32 structs, constants & source-generated [LibraryImport] P/Invokes
├── WindowHandler.json          ← default automatic window rules (copied beside the exe)
├── WindowHandler.ico           ← application & tray icon
├── WindowHandler.csproj        ← net10.0-windows/win-x64 WinExe single-file & Release auto-publish config
├── app.manifest                ← requireAdministrator application manifest
├── WindowHandler.Tests/        ← xUnit unit & Win32 integration-style tests
│   ├── WindowHandler.Tests.csproj
│   ├── WindowRulesTests.cs
│   ├── WindowControllerTests.cs
│   ├── WindowControllerTests.Effects.cs
│   ├── WindowControllerTests.Snap.cs
│   └── HotkeyWindowTests.cs
└── LICENSE                     ← MIT License
```

## License

Licensed under the [MIT License](LICENSE).
