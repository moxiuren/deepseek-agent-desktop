# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.0.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.0.10] - 2026-09-17

### Added
- **Native Top Bar Integrated Control Center**: Upgraded WPF top bar to a 34px unified control center incorporating Tool Call engine readiness status LED, auto-execution toggle, segmented capsule mode switcher (Standard / PTC / Plan), Team-Lead panel toggle drawer, and prompt management actions (Ctrl+P / Ctrl+I).
- **Single-Instance Penetration & Zombie Self-Healing**: Enhanced Mutex activation in `App.xaml.cs` with Win32 `EnumWindows`, `AllowSetForegroundWindow`, `SetForegroundWindow`, and automated orphan/zombie process termination.
- **TopBar Integration Verification Suite**: Added `scripts/verify-topbar-integration.ps1` ensuring complete dual-way synchronization between WPF controls and WebView2 JavaScript bridges.
- **Native Prompt Management Window**: Added `PromptWindow.xaml` and `PromptWindow.xaml.cs` providing a single-instance dialog with mode switching (standard / PTC / plan), real-time full prompt preview, reset-to-authoritative-defaults, and direct injection into web page.
- **Authoritative Prompt SSOT Persistence**: Added `PromptConfig.cs` persisting configuration at `%LOCALAPPDATA%\DeepSeek-Agent\prompt_config.json` with 8 Ironclad Rules base protocol and full 52-line Soul contract, with automatic self-healing.
- **RFC-0006 Automated Verification Suite**: Added `windows/scripts/verify-rfc0006-startup-and-prompt.ps1` integrated into `build.ps1`, asserting shortcut link, R2R compile, runspace warmup, SSOT prompt integrity, and plugin decoupling.

### Changed
- **Web UI Floating Bubble Cleanup**: Encapsulated web-side floating HUD, mode capsule, and lead pill buttons into native top bar, setting in-page overlay controls to `display: none` while retaining protocol callbacks.
- **ReadyToRun (R2R) AOT Compilation**: Enabled `<PublishReadyToRun>true</PublishReadyToRun>` in `DeepSeek.csproj` while strictly maintaining `<PublishSingleFile>false</PublishSingleFile>` to preserve PowerShell SDK compatibility.
- **In-Memory Stream Direct Reading**: Embedded `agent_bridge.js` and `plugin-loader.js` into assembly resources (`EmbeddedResource`), achieving 0 startup disk probing.
- **PowerShell Runspace Warmup**: Implemented silent background `Task.Run` pre-warming of persistent runspace upon startup with `CancellationTokenSource` window-closing guard.
- **Asynchronous Startup Pipeline**: Moved `CleanupLegacyDesktopLogSafe` to background thread to eliminate UI blocking.
- **Desktop Shortcut Direct-Link**: Re-targeted `DeepSeek Agent.lnk` directly to `%LOCALAPPDATA%\DeepSeek-Agent\DeepSeek.exe` with explicit `WindowStyle=1`.

### Removed
- **2-Second Startup Delay**: Completely removed `timeout /t 2 /nobreak` and legacy 9222 CDP port launching in `launch-deepseek.bat`.
- **Obsidian Startup I/O**: Decoupled `mode-soul-switcher.js` from startup cross-process IPC file reads (`loadSoulFromFile`), eliminating external file dependencies.

## [1.0.9] - 2026-09-15

### Added
- **Decoupled Terminal Output Router**: Added `TerminalOutputRouter.cs` as a pure stateless static routing engine for Windows terminal outputs, completely decoupled from WPF STA threads and GUI dependencies. Supports direct text transmission up to 16,000 characters, head/tail truncation preservation (7,500 + 7,500 chars), 5MB pre-guard against OOM, and Windows drive letter colon disambiguation.
- **Host Execution Offset Mechanism**: Added precision measurement of PowerShell/terminal execution time (`hostMs`) passed via IPC JSON to front-end bridge, dynamically offsetting UI pacing delays.
- **Single-Source Automation Test Suites**: Added builder verification scripts (`verify-rfc0005-router.ps1`, `verify-rfc0005-bridge-dynamic.ps1`, `verify-rfc0005-bridge-sync.ps1`) integrated into `build.ps1`, and 23 independent assertion tests in `tests/rfcs/rfc-0005/gatekeeper/GatekeeperVerification.ps1`.

### Changed
- **Single-Authority Dynamic Throttle**: Re-architected front-end queuing in `agent_bridge.js` with `DynamicThrottle` powered by `performance.now()` monotonic clock, eliminating the legacy `MIN_SEND_GAP_MS = 8000` hardcoded wait.
- **Attachment Lifecycle & DOM State Machine**: Enhanced `waitForAttachmentReady` with dynamic 3~10s timeout calculation based on file size and structured `{ ok, timedOut, elapsed }` return; integrated `attach_failed` IPC event loop in host `MainWindow.xaml.cs`.
- **DirectSend Clock Synchronization**: Enforced monotonic clock alignment via `syncDirectSendSuccess()` when HTTP API direct channel succeeds.
- **Memory Guard & Resource Cleanup**: Replaced per-element timeout timers with singleton 60s periodic cleanup for dormant `streamBuf` entries (>120s).
- **Zero CS Compiler Warnings**: Resolved all nullable reference type warnings in `MainWindow.xaml.cs` and `TerminalOutputRouter.cs`, achieving 0 Warning(s), 0 Error(s) in Release builds.

### Fixed
- **Terminal Output Lag**: Eliminated 16~25s terminal response delays caused by misrouting text output through attachment rendering.
- **Pre-Guard OOM Vulnerability**: Intercepted oversized files by checking `FileInfo.Length <= MaxUploadBytes` before calling `File.ReadAllBytes`.
- **Binary Corrupted Text Decoding**: Prevented binary files (>5MB) from corrupting text streams by returning formatted metadata fallback instead of invoking `ReadAllText`.
- **Windows Path Disambiguation**: Resolved path truncation issues where Windows drive letters (e.g. `C:\path:Prompt`) were misidentified as prompt parameter separators.

## [1.0.8] - 2026-09-15

### Added
- **Native Accelerator Hotkey**: Added `CoreWebView2Controller.AcceleratorKeyPressed` and `webView.PreviewKeyDown` dual-layer interception for `Ctrl+I`, eliminating global keyboard hooks.
- **Robust Rolling Log Manager**: Added safe rotating file logger with a 5MB size ceiling, maximum 2 historical slices (`deepseek.log.1`, `deepseek.log.2`), and explicit thread synchronization.
- **Heartbeat Denoising Filter**: Added silent filtering for high-frequency `[read_file] OK` events targeting `Task-State.md` while preserving critical error events.
- **Legacy Desktop Log Cleanup**: Added startup detector and safe removal logic for oversized `deepseek_debug.log` on the user's desktop.
- **Automated Verification Test Suite**: Added 4 builder verification test scripts in `windows/scripts/` and 21 independent assertion tests in `tests/rfcs/rfc-0004/gatekeeper/`.

### Changed
- **Version Alignment**: Bumped project and assembly version to `1.0.8` across `DeepSeek.csproj` and runtime binaries.
- **Log Path Convergence**: Relocated runtime logging to standard `%LOCALAPPDATA%\DeepSeek-Agent\logs\deepseek.log`.

### Removed
- **Low-Level Keyboard Hook**: Completely removed `WH_KEYBOARD_LL`, `SetWindowsHookEx`, `UnhookWindowsHookEx`, `CallNextHookEx`, and `LowLevelKeyboardProc`, eradicating antivirus false positives and system-wide input latency risks.
