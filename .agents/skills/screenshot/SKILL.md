---
name: screenshot
description: Capture a PNG screenshot of the visible Barotrauma window on the user's desktop session so the agent can inspect it with read_file.
---

# Screenshot Barotrauma

Captures the visible Barotrauma window to a PNG file for visual inspection with `read_file`.

> Do not read `scripts/screenshot.ps1` unless there is a problem, to save context.

## Usage

Run from the repository root (`c:\src\improved-bots`), then call `read_file` on the returned `path`:

```powershell
pwsh -NoProfile -ExecutionPolicy Bypass -File .agents\skills\screenshot\scripts\screenshot.ps1 -OutPath "<scratch-dir>\baro.png"
```

## Parameters
- `-OutPath` (default `$env:TEMP\barotrauma_screenshot.png`): Destination PNG file path.
- `-NoFocus`: Skip bringing the Barotrauma window to the foreground before capturing.
- `-ClientOnly`: Capture only the game client area without the window titlebar/borders.

Outputs JSON to stdout (`captured`, `path`, `width`, `height`, `pid`, `clientOnly`, `method`, `error`).
