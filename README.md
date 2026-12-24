# Crop Stage

Windows tray app with overlay utilities for pixel-precise layout work.

## Features

- **Sizing frame + screenshot** — draggable rectangle with configurable dimensions and one-click screenshot of its interior. Capture as lossless PNG or compressed WebP. Useful for cropping reference shots to exact sizes.
- **Region recording** — the record button next to the screenshot button records the frame interior to an H.264 MP4, without sound or cursor, until you press it again. The video goes where the screenshot would, with an `.mp4` extension. The frame blinks while recording and can't be moved or resized; hiding it stops and saves the recording. The frame must sit on a single monitor, and an odd width or height is recorded one pixel smaller, since H.264 needs even dimensions. With the clipboard set to **image**, the file itself is copied, ready to paste into a GitHub comment or a chat; with **path**, its path. While recording, the dialog shows Crop Stage's CPU load as Task Manager would.
- **Coordinate grid overlay** *(planned)* — per-monitor labeled grid for reading pixel positions directly off the screen.

## Requirements

Windows 10 version 2004 (build 19041) or later, the minimum the app is built for.

## Build

```
dotnet build src/CropStage.csproj -c Release
dotnet test tests/CropStage.Tests.csproj
```

## Hotkeys

| Hotkey | Action |
|--------|--------|
| `Ctrl+Shift+0` | Toggle sizing frame + dialog |
| `PrintScreen` | Take screenshot of frame interior |
| `Ctrl+PrintScreen` | Start or stop recording the frame interior |
| `Ctrl+Shift+9` | Click-drag to select an area; frame appears at the drawn rectangle |
| `Ctrl+Shift+8` | Click-drag to select an area and immediately save it to the quick-save folder (no dialog); the filename tags the timestamp with the app and window that occupy most of the shot. A hint shows whether the saved file's **path** or the **image** is copied to the clipboard — hold **Shift** while selecting to toggle |

Configurable in `config.json` next to the exe.

## Configuration

Edit `config.json` next to the exe, then pick **Reload config** from the tray **Config** submenu to apply changes without restarting the app (the same submenu also has **Open config file** and **Open config location**).

Available options:

| Key | Default | Description |
|-----|---------|-------------|
| `frameToggleShortcut` | `Ctrl+Shift+0` | Hotkey to toggle the sizing frame |
| `screenshotShortcut` | `PrintScreen` | Hotkey to capture the frame interior |
| `recordShortcut` | `Ctrl+PrintScreen` | Hotkey to start and stop recording the frame interior |
| `areaSelectShortcut` | `Ctrl+Shift+9` | Hotkey to enter click-drag area selection |
| `quickSaveAreaSelectShortcut` | `Ctrl+Shift+8` | Hotkey for quick-save area selection (captures immediately, no dialog) |
| `frameBorderColor` | `#FF0000` | Frame border color (hex) |
| `frameBorderThickness` | `2` | Frame border width in pixels |
| `defaultFrameWidth` | `1280` | Initial frame width in pixels |
| `defaultFrameHeight` | `800` | Initial frame height in pixels |
| `defaultScreenshotFolder` | `%USERPROFILE%\Pictures` | Default save folder (supports env vars) |
| `defaultScreenshotFilename` | `frame.png` | Default filename |
| `quickSaveFolder` | `%USERPROFILE%\Pictures` | Folder for quick-save captures; filenames are `YYYY-MM-DD HH-MM {App} - {Window title}.{png\|webp}` (or bare `YYYY-MM-DD HH-MM.{png\|webp}` when no app window dominates the capture); extension follows the **Image format** tray menu choice, or is `.mp4` for a recording. Supports env vars |

## License

MIT — see [LICENSE](LICENSE).
