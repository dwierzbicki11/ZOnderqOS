# ZonderqOS v2.0.0-alfa — Complete GUI Redesign, Typography & Performance Plan

**Branch:** `feat/v2-alpha-gui-redesign` (branched from `feat/v2-alpha-audit-hardening` @ `3693a39a`)  
**SDK Baseline:** Stock `Cosmos.Sdk/3.0.99` (.NET 10.0 NativeAOT) — no SDK modifications, no `GC.Collect()`, no SMP.  
**Release Phase:** **Alpha (`v2.0.0-alfa`)** — Feature Freeze remains `BLOCKED` pending physical ASUS X540LA verification.

---

## Stage 0 Audit Findings (Verified on `3693a39a`)

| Component | Audit Findings | Planned Modernization |
| :--- | :--- | :--- |
| `ModernFontAtlas.cs` / `UiTypography.cs` / `SmallTextRenderer.cs` | `ModernFontAtlas` used Cosmos's 16×32 monospace PSF2 console font (single 8×16 downsampled size), fell back to 5×7 `SmallTextRenderer` for `Small`, and downgraded Polish diacritics (`ą ć ę ł ń ó ś ź ż`) to plain ASCII. Most apps still rendered 5×7 bitmaps everywhere. | Pre-bake licensed **Noto Sans** (SIL OFL 1.1: `NotoSans-Regular.ttf` & `NotoSans-SemiBold/Bold.ttf`) into an embedded binary grayscale AA atlas (`NotoSansAtlas.bin`, ~45–55 KiB) with 4 true proportional sizes (`11px`, `13px`, `16px`, `21px`), native Polish glyphs, 8-level pre-blended LUT, zero per-frame allocations, and `SmallTextRenderer` preserved as `EmergencyBitmapFallback`. |
| `SystemTheme.cs` / `UiPalette.cs` | Missing full semantic design-system tokens (`WindowBackground`, `WindowBorder`, `WindowTitlebar`, `SurfaceElevated`, `SurfaceSelected`, `PrimaryText`, `SecondaryText`, `MutedText`, `AccentHover`, `Success`, `Warning`, `Error`, `ChartGrid`, `ChartBackground`, `InputBackground`, `ButtonBackground`, `TaskbarBackground`, `NotificationBackground`, `IconPlate`). | Implement all 24 semantic tokens across all 8 themes (`Zonderq Dark`, `Zonderq Light`, `OLED Midnight`, `Cyberpunk Neon` refined, `Nordic Frost`, `Retro Classic`, `Emerald Forest`, `Custom`) with zero heap allocations. |
| `Taskbar.cs`, `StartMenu.cs`, `NotificationCenter.cs`, `DesktopShortcut.cs`, `Window.cs` | Hardcoded dark RGB literals (`Color.FromArgb(13,17,22)`, `(24,29,35)`, `(20,25,31)`, `(232,237,242)`) broke `Zonderq Light` and reduced icon legibility on dark wallpapers. Toast width (`414×98px`) covered Task Manager controls and lacked a direct close (`X`) button. | Bind 100% of chrome to `SystemTheme` semantic tokens, add theme-adaptive icon plates on desktop shortcuts, upgrade Start Menu / Taskbar / Window chrome to Noto Sans typography, compact notification toasts (`<= 312×66px` with manual `X` dismiss button, 4s auto-dismiss, slide-in/out animation, multi-toast queue indicator). |
| `TaskManagerModernApp.cs` | Opened to `Processes` by default; hardcoded dark RGB colors (`Chrome`, `Sidebar`, `Color.WhiteSmoke`); Overview had 5 basic cards instead of a modern 6-card dashboard (`CPU`, `RAM`, `Storage`, `Network`, `GPU`, `Hardware Health`) + dual charts + Top Processes + System Info; `800×600` Performance tab showed bare text without graph. | Upgrade to full theme-aware Task Manager 2.0: 6-card Overview dashboard with real telemetry & live CPU/RAM charts + Top Processes + Hardware Status + System Info; modern Noto Sans typography; full Performance charts (CPU Total/Logical, Memory, Storage, Network, GPU) with 60s ring buffers and compact `800×600` chart rendering; zero fake PIDs/processes. |
| `SettingsApp.cs`, `FileManagerApp.cs`, `ThemeStudioApp.cs`, `AboutApp.cs`, `Demo3DApp.cs` | `SettingsApp` and `FileManagerApp` used `static readonly Color` dark constants; `AboutApp` had Polish title `"O ZOnderqOS"`, `"ZOnderqOS 1.0 Alpha"`, and stale `"COSMOS SDK 3.0.95"`. | Migrate all colors to `SystemTheme` tokens, apply Noto Sans hierarchy, add RGB slider/preset controls in Theme Studio, unify OS branding. |
| `KernelBuildInfo.cs` / `GuiManager.cs` / `SystemUpdaterApp.cs` | Conflicting version strings across watermark (`v2.0.0-alfa` + `Version 1.0.2`), About (`1.0 Alpha` + `3.0.95`), and Updater (`3.0.95`). | Establish `KernelBuildInfo` as the single source of truth (`DisplayVersion = "v2.0.0-alfa"`, `KernelVersion = "1.0.2"` preserved for OTA compatibility, `KernelBuild = 3120`, `CosmosVersion = "Cosmos 3.0.99 Native Core"`). |
| `SoftwareRenderer3D.cs` / `Demo3DApp.cs` | 11 FPS / `69.90 ms/frame` caused by per-pixel barycentric recomputation, full `448×310` clear every frame, unclipped full-viewport blit, and re-rasterizing static scenes while idle. | Implement incremental scanline Z-buffer rasterizer (zero per-pixel barycentric division), dirty bounding-box clear & blit, cached idle scene blit when rotation/drag is inactive, and detailed per-stage timing breakdown (`Transform`, `Raster`, `Blit` tenths of ms). |

---

## Execution Stages & Acceptance Gates

- **Stage 1:** Licensed Noto Sans multi-size grayscale AA font atlas (`11/13/16/21px`) + Polish glyphs + `ModernFontAtlas` / `UiTypography`.
- **Stage 2:** Complete ZonderqOS Design System tokens in `SystemTheme` & `UiPalette`.
- **Stage 3:** Task Manager 2.0 full visual & responsive redesign (`1360×768` & `800×600`, 100% real telemetry).
- **Stage 4:** Theme Engine 2.0 system-wide propagation across shell & all core apps + refined Cyberpunk/Light/Dark contrast.
- **Stage 5:** Desktop icons (high-contrast theme-aware plates), Taskbar, Start Menu, Window chrome.
- **Stage 6:** Compact, non-intrusive Notification Toasts & themed Notification Center with manual `X` close & auto-dismiss.
- **Stage 7:** Unified System Versioning via `KernelBuildInfo` across watermark, About, Task Manager, Updater, Sysinfo.
- **Stage 8:** Multi-scenario RAM stability experiments in real QEMU (`Idle`, `Task Manager`, `Tabs`, `Theme Switching`, `Window Open/Close`, `Demo3D Idle/Rotating`) without `GC.Collect()`.
- **Stage 9:** `SoftwareRenderer3D` scanline Z-buffer + dirty-bounds optimization with before/after benchmarks.
- **Stage 10:** Real QEMU screenshot capture & visual review in `docs/screenshots/gui-redesign-v2-alpha/` at `1360×768` and `800×600`.
- **Stage 11:** Full regression suite (`./verify-builds.sh`, `patch-iso-bootguard.sh`, 7 host C# smoke suites, `pytest -q`, real QEMU/OVMF BootGuard & Dual-Boot verification).
