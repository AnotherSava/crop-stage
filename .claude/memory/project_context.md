---
name: crop-stage project context
description: What this project is, what's shipped vs planned, and the Grammarly focus-lag gotcha discovered during development
type: project
---
This project (formerly `screen-tools`) is a .NET 10 WinForms tray + WPF overlay app that replaces the old Python + AutoHotkey `tools/overlay_grid/` in the toolbox repo. Stack and structure mirror the achievement-overlay repo.

**Shipped**:
- Sizing frame + screenshot (Ctrl+Shift+0, PrintScreen). Frameless dialog with Size/Folder/Filename fields, a compact toggle and a big Screenshot button. The dialog sits flush below the frame, and dimension changes pivot at the bottom-left corner. The frame is a single transparent topmost window ([[project_sizing_frame_dpi]] says why). A screenshot captures without hiding anything, since the UI is outside the capture rect, and flashes the frame red→white→red via `ColorAnimation`. ESC to dismiss is wired via Win32 `RegisterHotKey`, not WPF `PreviewKeyDown`, which Grammarly intercepts (see learnings).
- Area select (Ctrl+Shift+9): click-drag a rectangle and the frame appears there. Quick-save area select (Ctrl+Shift+8) saves the area straight to the quick-save folder.
- Region recording (Ctrl+PrintScreen, or the Record button): the frame interior to an H.264 MP4, software-encoded, with a CPU readout in the dialog while recording.

**Planned**: a coordinate grid overlay (per-monitor labeled grid); no spec has been written yet.

**Why:** The old Python+AHK version couldn't support features like drag-to-resize corner handles on the frame. .NET gives a proper path for richer UI.

**How to apply:** When working here, follow the feature-folder pattern (`src/Features/<Name>/`). Shared infrastructure (AppConfig, Logger, GlobalHotkey, TrayApplicationContext) lives at `src/` root. Config schema is in `config/default.json`; runtime state (frame dimensions, last folder/filename) goes to `state.json` next to the exe. Deploy with the deploy skill, which reads the committed `config/deploy.env` (`DEPLOY_TYPE=dotnet`, `INSTALL_DIR`) and installs there.

**Burned-in gotcha:** Mysterious TextBox focus lag in the dialog on 2026-04-13 turned out to be **Grammarly** running in the background and subclassing edit controls globally. If the user reports focus lag again on this project (or any other .NET UI project), ask about Grammarly first — or similar writing assistants, IMEs, password managers that hook text input — before chasing WPF/WinForms internals.
