# Zenless Wallpaper

A Windows 11 tray app that gives each monitor a ZZZ character wallpaper with a cursor-following reveal effect.

- **Base layer:** Windows' own wallpaper is set to the assigned character's `image003.png` per monitor through `IDesktopWallpaper` as a fallback.
- **Desktop background layer:** one raw DirectComposition/D3D11 window per assigned monitor is parented to `Progman`, z-ordered below `SHELLDLL_DefView` and above the wallpaper `WorkerW`. It draws an opaque base image plus the radial reveal, so icons and all app windows stay above it and clicks never reach it.
- **Restore:** the original wallpaper paths, wallpaper position, and solid background color are saved on the first apply and restored on Exit.

## Requirements

- Windows 11.
- **.NET 10 SDK** to build.
- **.NET 10 Desktop Runtime** to run a published copy.
- **Vortice 3.8.3** NuGet bindings: `Vortice.Direct3D11`, `Vortice.DXGI`, `Vortice.D3DCompiler`, `Vortice.DirectComposition`.

## Quick start

```bat
run.cmd
```

Builds and starts the tray app.

The repository includes the `ZenlessWallpaper.sln` solution. To build the whole solution in Release:

```bat
dotnet build ZenlessWallpaper.sln -c Release
```

To publish framework-dependent output:

```bat
publish.cmd
dist\ZenlessWallpaper.exe
```

The default publish uses no RID and no self-contained runtime, so the .NET 10 Desktop Runtime must be installed to run it.

To publish a self-contained single-file `win-x64` build instead:

```bat
publish.cmd selfcontained
dist\ZenlessWallpaper.exe
```

`publish.cmd` deletes `dist` before each run. Any first argument other than `selfcontained` is ignored, so the default framework-dependent publish is used.

## Usage

- Double-click the tray icon, or right-click → **Settings**.
- Choose a character per monitor, or **None**.
- Adjust **Reveal radius** (60-800 DIP; default 200).
- Adjust **Edge blur** (0-48 DIP; default 16). A larger value widens the soft reveal falloff.
- Click **Save & Apply**; the wallpaper and reveal manager update immediately.
- **Start with Windows** adds/removes the HKCU Run entry when saving.
- Closing Settings hides it to the tray. Use tray → **Exit** to restore the original wallpaper and quit.
- Tray → **Reload** re-reads config and rescans the library.

The reveal circle only appears on the monitor under the cursor and only when that monitor has an assigned character.

## NVIDIA overlay hint

On NVIDIA systems the GeForce overlay can treat `ZenlessWallpaper.exe` as a game and show its "Press Alt+Z" hint over the wallpaper. The app can stop that by writing an NVIDIA DRS application profile entry for this executable with setting `0x809D5F60 = 0x10000000`.

- Tray -> **Fix NVIDIA overlay hint…** (one UAC prompt; the GUI itself keeps running unelevated).
- Or run `ZenlessWallpaper.exe --fix-nvidia-overlay` (add `--quiet` to skip the result dialog).

Writing an NVIDIA profile requires administrator rights. The setting is stored per executable path, so rerun the action if the executable moves.

## Library and first run

The library is organized as `ZZZ Mindscape Cinema Wallpapers\<Faction>\<Agent>\`. Scanning is recursive and case-insensitive; `bin`, `obj`, `.git`, and `node_modules` are skipped. Each image-backed agent folder needs `image003.png` + `image004.png` + `overlay.jsonc`. Placeholder folders (through Phoenix Reffaella, 61 released agents) exist with a basic `overlay.jsonc` and empty `color` fields for you to fill. Existing assignments are keyed by the agent folder name and are unchanged by the move. `overlay.shared.jsonc` remains at the library root and is found by upward search from each agent folder.

On first run the app walks up to seven parents from its executable folder looking for `ZZZ Mindscape Cinema Wallpapers`, or a folder whose immediate children contain character pairs. The resolved path is saved.

Override explicitly:

```bat
ZenlessWallpaper.exe --library "D:\Wallpapers\ZZZ Mindscape Cinema Wallpapers"
```

The override is saved. **Browse...** and **Rescan** are also available in Settings.

## Character text overlay

Each character folder can contain `overlay.jsonc` (or `overlay.json`) beside `image003.png`. It draws a name line flush to the bottom edge and a faction line flush to the top edge, both centered on the monitor. The top/bottom text is intentionally overscanned by 2 reference px (scaled by monitor height), so glyphs clip slightly into the top/bottom screen edges and no visible gap remains. Shared text layout lives in `overlay.shared.jsonc` (or `overlay.shared.json`) at the library root, searched upward from each character folder. It holds `nameFontSize`, `factionFontSize`, `fontFamily`, `letterGap`, `nameOffsetY`, and `factionOffsetY`; it is authoritative, so old per-character copies of those keys are ignored. If the shared file is missing, defaults are 72/40/Elephant/0/0/0. Per-character `overlay.jsonc` holds only character-specific keys: `name`, `faction`, `color` (`#AARRGGBB` or `#RRGGBB`), `uppercase`, `enabled`, `background`, `backgroundTint`, `backgroundTintWidth`, `backgroundVersion`, and `backgroundBlur`. `nameOffsetY` and `factionOffsetY` are physical screen pixels (positive = down): the shared file currently uses 4 and -7, so the name moves down 4 px after overscan and the faction's final position is `-overscan + factionOffsetY` (about 7/8/9 px into the top edge at 1080/1440/2160). Text is uppercased by default; set `uppercase: false` to keep the configured casing. A single space is inserted automatically after `"` and before `"` when missing. Sizes and gaps are 1080p reference pixels and scale by monitor pixel height / 1080, independent of Windows DPI: 560 renders 560 px at 1080p, about 747 px at 1440p, and 1120 px at 4K. The valid size range is 8-65536 reference pixels. `letterGap: 0` makes adjacent letters touch while digits and punctuation keep normal advance spacing; negative values down to -1000 reference px tighten or overlap letters without changing digit/punctuation advances. Oversized text is rendered at the requested size and cropped to the monitor viewport (name bottom-anchored, faction top-anchored), never scaled down; only malformed values are rejected. At raster time the line is trimmed only on faint top/bottom AA rows below 64 alpha; the full horizontal width is kept, so text stays horizontally centered without a translucent gap. Text color is per character: set `"color": "#RRGGBB"` or `"color": "#AARRGGBB"` in that character's `overlay.jsonc`. It is optional and defaults to white. The overlay also shows a static full-screen `#0d0d0d` background by default. It replaces the image/reveal and keeps the text on top; outside the cursor circle it stays black/tinted, while the circle cuts through and reveals the selected texture. Left and right edges tint toward the character's `color`; `backgroundTint` sets the strength (default 0.115) and `backgroundTintWidth` sets the fraction of monitor width per side over which the tint fades inward (default 0.18, clamped 0-0.5). The furthest edge is the character color multiplied by `backgroundTint` over black, fading to `#0d0d0d` inward over `backgroundTintWidth`; for example Ellen's `#fc3576` at 0.115 is about `#1d060e`. `backgroundTint` is the edge-color intensity, not a no-op: `backgroundTint: 0` makes the edge fade to pure black instead of the character color. `backgroundVersion` selects `backgrounds/mindscape_vN.png` for N = 1-3 (default 1); the cursor circle reveals that texture while the rest stays black/tinted. Current random assignments: Anby 2, Anton 2, Ben 3, Billy 3, Corin 2, Ellen 1, Grace 3, Koleda 1, Lucy 2, Lycaon 3, Nekomata 3, Nicole 3, Piper 2, Rina 1, Soldier 11 1, Soukaku 1. A missing texture logs a warning and leaves the circle area plain black. `backgroundBlur` sets a very slight Gaussian blur radius in 1080p reference pixels on the selected texture inside the circle (default 1.5, clamped 0-20, scaled by monitor height/1080); 0 disables it. Set `"background": false` to restore the normal image/reveal. `enabled: false` disables the background and text together. Edits apply after Settings **Save & Apply** or tray **Reload**.

## Alignment

Windows is set to `DESKTOP_WALLPAPER_POSITION.Stretch` (2) when a character is applied. The reveal shader samples `image004.png` in normalized monitor UV, and the full texture maps linearly to the monitor rectangle, so both layers use the same non-cropping scale. The original wallpaper position is saved before the first apply and restored on Exit.

Note: the source images are not exactly 16:9 (for example 1318x729). Stretch keeps both layers aligned even though the aspect ratio is slightly different from the monitor.

## DirectComposition desktop background

The reveal is a desktop background layer, not a top-level overlay:

```
Progman
 |- SHELLDLL_DefView   (icons, above us)
 |- DComp overlay       (opaque base + reveal)
 \- WorkerW             (wallpaper behind us)
```

- Each assigned monitor gets its own raw Win32 window with `WS_EX_NOREDIRECTIONBITMAP | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE` and `WS_POPUP`. It is not transparent and never activates.
- `SetParent(hwnd, Progman)` and `SetWindowPos(hwnd, SHELLDLL_DefView, ...)` place it immediately below the icon layer. The wallpaper `WorkerW` is pushed behind it once.
- Position uses `ClientToScreen(Progman, 0,0)` so monitor rectangles are expressed as Progman child coordinates.
- A hardware D3D11 device, a composition swap chain (`B8G8R8A8_UNorm`, 2 buffers, `FlipSequential`, `AlphaMode.Ignore`), and a DComp target/visual are created for each hosted window.
- The opaque HLSL shader samples `image003.png` at `t0` and `image004.png` at `t1`. It blends the reveal with `featherPx = EdgeBlurDips * monitorScale` (default `EdgeBlurDips = 16`, range 0-48) and outputs alpha 1. The falloff is a wide, gaussian-smoothed S-curve (`smoothstep`-shaped with a `pow(a, 1.35)` shoulder) so the edge reads as blur rather than a crisp anti-aliased line; the interior stays solid inside `radius - featherPx`.
- The circle center follows a critically damped spring (`omega = 12.0 rad/s`) in monitor-local physical pixels. Only the monitor under the cursor gets the circle; the other assigned monitors remain base-only.
- Frames are presented only while the active monitor's target changes or the spring is still moving.
- No `WindowFromPoint`, hover hide, click-through, `WM_NCHITTEST`, or `WM_MOUSEACTIVATE` is used. Icons and app windows are above the background by construction.

If D3D11, DirectComposition, swap-chain, or Progman hosting fails, the exact HRESULT/Win32 error is logged and that overlay is not shown; the real-wallpaper base remains visible.

## Original wallpaper restore

Originals are written to:

`%AppData%\ZenlessWallpaper\wallpaper-originals.json`

The file is created only on the first apply and is **never overwritten**. It contains:

- per-monitor wallpaper paths (empty means the desktop used no wallpaper path),
- global wallpaper position,
- global background color (`GetBackgroundColor`).

On Exit, the app restores the saved position, background color, and each saved wallpaper. If any saved path is empty, it calls `SetWallpaper(null, null)` once to clear all monitors, then restores the saved background color and position, then sets each non-empty per-monitor path. Monitors whose wallpaper IDs no longer exist are skipped and logged. Every COM HRESULT is logged. If any restore step fails, the originals file is kept for a later retry.

**Solid-color caveat:** Windows may report empty wallpaper paths for a solid-color desktop. The app handles this by clearing all wallpapers in one call and restoring the saved background color. A Windows slideshow/Spotlight configuration is not fully representable through `IDesktopWallpaper`; only the path/clear state and color are restored.

## Config, logs, diagnostics

| Item | Location |
|---|---|
| Config | `%AppData%\ZenlessWallpaper\config.json` |
| Original wallpaper backup | `%AppData%\ZenlessWallpaper\wallpaper-originals.json` |
| Logs | `%AppData%\ZenlessWallpaper\logs\app.log` |
| Diagnostics | `%TEMP%\zenless-wallpaper-diagnostics.txt` |
| Wallpaper map | `%TEMP%\zenless-wallpaper-map.txt` |

Read-only diagnostics:

```bat
ZenlessWallpaper.exe --diagnostics
ZenlessWallpaper.exe --wallpaper-map
ZenlessWallpaper.exe --gpu-probe
ZenlessWallpaper.exe --dcomp-probe
ZenlessWallpaper.exe --progman-probe
```

The first two print COM availability, current/saved position and background color, every `IDesktopWallpaper` monitor ID + RECT + matched `\\.\DISPLAYn`, current wallpaper, and mapping errors. Neither calls `SetWallpaper` or creates windows. `--gpu-probe` creates no window and validates the D3D11 device, HLSL compile, and DirectComposition device; it writes `%TEMP%\zenless-gpu-probe.txt`. `--dcomp-probe` creates a hidden window and validates the composition swap chain, DComp target/visual, commit, and `Present`; it writes `%TEMP%\zenless-dcomp-probe.txt`. `--progman-probe` creates a hidden overlay for every monitor, reparents each to Progman below DefView and above WorkerW, verifies ancestor/rect/z-order, creates per-monitor DComp targets and composition swap chains, and presents once. It also asserts the new `IsInDesktopStack` predicate for all overlays (`AllOverlayStackCheck`) and that a repeated pure check mutates nothing (`StackCheckIdempotent`); it writes `%TEMP%\zenless-progman-probe.txt`.

## Performance

- The desktop background overlay draws both `image003.png` and `image004.png`, so each assigned monitor has two monitor-sized BGRA swap-chain buffers: roughly **2x15 MB at 1440p** and **2x33 MB at 4K**, plus the two source textures.
- One overlay exists per assigned monitor; all are hosted in the desktop background. Only the monitor under the cursor receives the reveal circle.
- The full-screen triangle, base/reveal sampling, radial gradient, and DirectComposition composition run on the GPU.
- Frames are presented only while the active monitor's target changes or the spring is still moving; when settled, presents stop and the last frame remains.
- Inactive overlays are not re-rendered and hold their last base-only frame.

## Limitations

- Desktop only; no lock screen, UAC/secure desktop, or other user sessions.
- The reveal is part of the desktop background, not a top-level overlay. It requires the Windows 11 `Progman` / `SHELLDLL_DefView` / `WorkerW` child-window stack.
- One overlay exists per assigned monitor; only the monitor under the cursor receives the circle. The other overlays show their base image only.
- If Progman hosting or DirectComposition fails, the overlay is skipped and the real wallpaper remains visible.
- Explorer can recreate the desktop windows; re-apply after an Explorer restart if the hosted overlays disappear.
- Wallpaper monitor IDs are matched to display devices by RECT; if they cannot be matched it logs and leaves the wallpaper untouched rather than guessing.
- Display topology changes re-apply the wallpaper and reveal assignments through the 2-second watchdog.
- The watchdog z-order check is pure/passive every 2 seconds. A repair (re-host and optional WorkerW push) happens only after 3 consecutive failed checks and a 30-second cooldown, so a healthy desktop stack is never touched. `WM_SPAWN_WORKER` is sent only when discovery finds no usable WorkerW at all.
- Windows owns the wallpaper; another wallpaper app or Windows personalization change can override it.
- Source PNG files are never modified.

## Troubleshooting

- **No characters found** — set the library folder in Settings and click **Rescan**. Confirm each character folder has both PNGs.
- **Wallpaper does not change / no reveal** — run `ZenlessWallpaper.exe --diagnostics` and inspect the `[Wallpaper]` section and logs. If COM or monitor mapping fails, the app intentionally leaves the wallpaper untouched.
- **Original wallpaper not restored** — if the originals file still exists after Exit, a restore call failed; check the log and run Exit again after the display configuration is stable.
- **Reveal mismatched on a mixed-DPI setup** — the shader radius uses the matched monitor's `DpiX/96`; move the cursor once after a display/DPI change to refresh geometry.
- **No reveal / desktop background not replaced** — run `--progman-probe` and inspect `%TEMP%\zenless-progman-probe.txt` plus the log. Hosting or DirectComposition failures skip the overlay; the real wallpaper remains.
- **Second instance** — only one GUI instance runs per session.
