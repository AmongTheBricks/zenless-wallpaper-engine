# Zenless Wallpaper

A Windows 11 tray app that gives each monitor a ZZZ character wallpaper with a cursor-following reveal effect.

## Disclaimer

This is an **unofficial fan project**. It is not affiliated with, sponsored by, or endorsed by HoYoverse, miHoYo, or the Zenless Zone Zero project, nor with Wallpaper Engine by Kristjan Skutta.

- Zenless Zone Zero and all related names, characters, and marks belong to their respective owners.
- No game artwork, bundled fonts, or other first-party assets are included in this repository. The app ships no character images; users supply their own images. The UI only references an optional locally installed font (see [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)).
- The project source is released under the MIT license (see [LICENSE](LICENSE)); third-party components and model weights are described in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

> © All rights reserved by miHoYo. Other properties and any right, title, and interest thereof and therein (intellectual property rights included) not derived from Zenless Zone Zero belong to their respective owners.

- **Base layer:** the Windows wallpaper is never modified. The app makes no `IDesktopWallpaper` changes, so the user's wallpaper image, position, and background color stay exactly as set while the app runs and after it exits.
- **Desktop background layer:** one raw DirectComposition/D3D11 window per assigned monitor is parented to `Progman`, z-ordered below `SHELLDLL_DefView` and above the wallpaper `WorkerW`. It draws an opaque background plus the character layer (`image-c0.png`, with `image-c3.png` revealed by the radial circle), so icons and all app windows stay above it and clicks never reach it.
- **No restore:** nothing is saved or restored because nothing is changed. Exit only disposes the overlays.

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

## Planned work

**Left to do:**

- Code cleanup.
- Clean up this README. It has grown large and dense; tighten wording, split long paragraphs, and remove repetition.
- Separate the GUI from the backend. This is probably mostly done already, but it has not been fully verified.
- Linux support.
- A single script to process every image (upscale + align).
- Image alignment for upcoming characters: Severian, Sunbringer, Robin, and Kafka.

**Nice to have:**

- Port the GUI to HTML/CSS as a web app for easy portability.

## Usage

- Double-click the tray icon, or right-click → **Settings**.
- Choose a character per monitor, or **None**.
- Adjust **Reveal radius** (60-800 DIP; default 200).
- Adjust **Edge blur** (0-48 DIP; default 16). A larger value widens the soft reveal falloff.
- Click **Save & Apply**; the overlays update immediately.
- **Start with Windows** adds/removes the HKCU Run entry when saving.
- The title-bar **X** (or **Close the application**) exits the app and removes the overlays. **Minimize** / **Minimize to tray** hides Settings in the system tray instead. Use tray → **Exit** to quit from there. The Windows wallpaper itself is never touched.
- Tray → **Reload** re-reads config and rescans the library.

The reveal circle only appears on the monitor under the cursor and only when that monitor has an assigned character.

## NVIDIA overlay hint

On NVIDIA systems the GeForce overlay can treat `ZenlessWallpaper.exe` as a game and show its "Press Alt+Z" hint over the wallpaper. The app can stop that by writing an NVIDIA DRS application profile entry for this executable with setting `0x809D5F60 = 0x10000000`.

- Tray -> **Fix NVIDIA overlay hint…** (one UAC prompt; the GUI itself keeps running unelevated).
- Or run `ZenlessWallpaper.exe --fix-nvidia-overlay` (add `--quiet` to skip the result dialog).

Writing an NVIDIA profile requires administrator rights. The setting is stored per executable path, so rerun the action if the executable moves.

## Library and first run

The library is organized as `ZZZ Mindscape Cinema Wallpapers\<Faction>\<Agent>\`. Scanning is recursive and case-insensitive; `bin`, `obj`, `.git`, and `node_modules` are skipped. Each image-backed agent folder needs `image-c0.png` + `image-c3.png` + `overlay.toml`. Each folder also contains an `image-c6.png`, but this app does not use it. Placeholder folders (through Phoenix Reffaella, 62 released agents) exist with a basic `overlay.toml` and empty `color` fields for you to fill. Existing assignments are keyed by the agent folder name and are unchanged by the move. `overlay.shared.toml` remains at the library root and is found by upward search from each agent folder.

On first run the app walks up to seven parents from its executable folder looking for `ZZZ Mindscape Cinema Wallpapers`, or a folder whose immediate children contain character pairs. The resolved path is saved.

Override explicitly:

```bat
ZenlessWallpaper.exe --library "D:\Wallpapers\ZZZ Mindscape Cinema Wallpapers"
```

The override is saved. **Browse...** and **Rescan** are also available in Settings.

## Character text overlay

Each character folder can contain `overlay.toml` beside `image-c0.png` and `image-c3.png`. It draws a name line flush to the bottom edge and a faction line flush to the top edge, both centered on the monitor. The top/bottom text is intentionally overscanned by 2 reference px (scaled by monitor height), so glyphs clip slightly into the top/bottom screen edges and no visible gap remains. Shared text layout lives in `overlay.shared.toml` at the library root, searched upward from each character folder. It holds `nameFontSize`, `factionFontSize`, `fontFamily`, `letterGap`, `nameOffsetY`, and `factionOffsetY`; it is authoritative, so old per-character copies of those keys are ignored. If the shared file is missing, defaults are 72/40/Elephant/0/0/0. Per-character `overlay.toml` holds only character-specific keys: `name`, `faction`, `color`/`color-2`/`alt`/`alt-2`, the background-gradient keys `gradient-top`/`gradient-bottom` (alias `gradient-right`) or `gradient-top-left`/`gradient-bottom-left`/`gradient-top-right`/`gradient-bottom-right`, `alt-gradient-direction`, `backgroundStyle`, `uppercase`, `enabled`, `background`, `backgroundTint`, `backgroundTintWidth`, `backgroundVersion`, and `backgroundBlur`. The files are TOML: comments start with `#`, and hyphenated keys such as `gradient-top` are bare keys. Colors are `#AARRGGBB` or `#RRGGBB`. `nameOffsetY` and `factionOffsetY` are physical screen pixels (positive = down): the shared file currently uses 4 and -7, so the name moves down 4 px after overscan and the faction's final position is `-overscan + factionOffsetY` (about 7/8/9 px into the top edge at 1080/1440/2160). Text is uppercased by default; set `uppercase = false` to keep the configured casing. A single space is inserted automatically after `“` and before `”` when missing. Sizes and gaps are 1080p reference pixels and scale by monitor pixel height / 1080, independent of Windows DPI: 560 renders 560 px at 1080p, about 747 px at 1440p, and 1120 px at 4K. The valid size range is 8-65536 reference pixels. `letterGap = 0` makes adjacent letters touch while digits and punctuation keep normal advance spacing; negative values down to -1000 reference px tighten or overlap letters without changing digit/punctuation advances. Oversized text is rendered at the requested size and cropped to the monitor viewport (name bottom-anchored, faction top-anchored), never scaled down; only malformed values are rejected. At raster time the line is trimmed only on faint top/bottom AA rows below 64 alpha; the full horizontal width is kept, so text stays horizontally centered without a translucent gap.

The shared file also accepts `scrollSpeed` (shared only; per-character copies are ignored), a number in 1080p reference pixels per second, default 60 and clamped to 0-600. With a positive value the top faction line scrolls right and the bottom name line scrolls left; repeats are separated by the configurable `scrollGap` blank space. `scrollGap` is also shared only, in 1080p reference pixels, default 600 and clamped to 0-4000, and scales by monitor pixel height / 1080. One phase is shared by every monitor and derived from absolute elapsed time, so 60 Hz and 144 Hz displays move identically with no drift. The speed is scaled by monitor pixel height / 1080, so every screen moves at the same visual rate regardless of resolution. In scroll mode the text gradient is anchored to the SCREEN — horizontal gradients run across the monitor width and diagonal gradients across width+height — so the gradient stays still while the glyphs slide through it. `scrollSpeed: 0` restores the static, centred text and keeps the gradient baked into each glyph. When scrolling, each line is rasterized at its FULL width so the entire name/faction passes by (no screen-width cropping). Lines that would exceed the 16384 px texture limit are scaled down to fit and a warning is logged. Static mode keeps the centred, viewport-cropped strip.

**Color schema**

- `color`: bottom name text, always. An empty `color` (or an invalid value) means white.
- `color-2`: optional second color for a diagonal bottom-name gradient; when set, the name runs from `color` at top-left to `color-2` at bottom-right.
- `alt`: top faction text outside the cursor circle. If omitted it falls back to `color`.
- `alt-2`: optional second alt color. The top alt text runs from `alt` at top-left to `alt-2` at bottom-right, except for Sunna and Nangong Yu when `"alt-gradient-direction": "horizontal"`, where it runs from `alt` at the left edge to `alt-2` at the right edge.
- Inside the cursor circle the top text brightens to the main `color`/`color-2` gradient; outside the circle it uses `alt`/`alt-2`.
- Empty optional colors (`color-2`, `alt`, `alt-2`, and the gradient keys) are omitted, so no gradient is applied.

**Background**

The overlay still draws a static full-screen `#0d0d0d` background by default, replacing the image/reveal and keeping text on top. Outside the cursor circle it stays black/tinted; the circle cuts through and may reveal a per-character gradient or the old `backgrounds/mindscape_vN.png` texture. Left and right edges tint toward the character's `color`; `backgroundTint` sets the strength (default 0.115) and `backgroundTintWidth` sets the fraction of monitor width per side over which the tint fades inward (default 0.18, clamped 0-0.5). The furthest edge is the character color multiplied by `backgroundTint` over black, fading to `#0d0d0d` inward over `backgroundTintWidth`; for example Ellen's `#fc3576` at 0.115 is about `#1d060e`. `backgroundTint` is the edge-color intensity, not a no-op: `backgroundTint = 0` makes the edge fade to pure black instead of the character color.

- `gradient-top` / `gradient-bottom` (alias `gradient-right`): per-character background gradient inside the circle. By default it runs top-left (`gradient-top`) to bottom-right (`gradient-bottom`). If only one of the pair is set, both ends use that color.
- If all four of `gradient-top-left`, `gradient-bottom-left`, `gradient-top-right`, and `gradient-bottom-right` exist, they are used as a bilinear 4-corner gradient instead.
- `backgroundStyle`: `gradient` (default/auto), `texture` (old `backgrounds/mindscape_vN.png` inside the circle), or `tint` (old black+tint, no inner gradient). Auto uses the 4-corner gradient when all four corner keys exist, the 2-corner gradient when `gradient-top`/`gradient-bottom` exist, and otherwise the tint.
- `backgroundVersion` selects `backgrounds/mindscape_vN.png` for N = 1-3 (default 1) when `backgroundStyle` is `texture`; the cursor circle reveals that texture while the rest stays black/tinted. Current random assignments: Anby 2, Anton 2, Ben 3, Billy 3, Corin 2, Ellen 1, Grace 3, Koleda 1, Lucy 2, Lycaon 3, Nekomata 3, Nicole 3, Piper 2, Rina 1, Soldier 11 1, Soukaku 1. A missing texture logs a warning and leaves the circle area plain black. `backgroundBlur` sets a very slight Gaussian blur radius in 1080p reference pixels on the selected texture inside the circle (default 1.5, clamped 0-20, scaled by monitor height/1080); 0 disables it.
- Set `"background": false` to restore the normal image/reveal. `enabled: false` disables the background and text together. Edits apply after Settings **Save & Apply** or tray **Reload**.

## Layering & scaling

Each monitor composites, back to front: the background, the top faction text, the character layer (`image-c0.png`, with `image-c3.png` revealed inside the cursor circle), then the bottom name text. Every artwork file is uploaded to the GPU as its full canvas — no pixels are trimmed or re-cropped on the CPU. The pixel shader then samples with a fixed 20 source-pixel band removed from the top and bottom of every layer (applied identically to all layers, so they stay pixel-aligned). The cropped sprite is scaled by height only: its cropped height maps to the monitor height, it is centred both horizontally and vertically, and the excess width bleeds off-screen and is clipped. Width never influences the scale, and the character is never stretched to the monitor rectangle. The reveal strength still scales with `opacity`.

## Alignment

The overlay samples `image-c0.png`, `image-c3.png` and `image-c6.png` through the same full-canvas, 20-pixel top/bottom crop and height-fit transform, so every layer stays aligned. Alignment happens entirely inside the overlay: the app never changes the Windows wallpaper position, background color, or image, so the user's wallpaper fit setting is irrelevant to the reveal and is left untouched.

Note: the source images are not exactly 16:9, but because every layer uses the same cropped height fit and the same horizontal and vertical centring, they stay aligned even though the aspect ratio is slightly different from the monitor.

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
- The opaque HLSL shader draws the character layer from `image-c0.png` at `t0` and `image-c3.png` at `t1`, compositing it between the faction and name text and mixing toward c3 inside the cursor circle. The circle uses `featherPx = EdgeBlurDips * monitorScale` (default `EdgeBlurDips = 16`, range 0-48) and outputs alpha 1. The falloff is a wide, gaussian-smoothed S-curve (`smoothstep`-shaped with a `pow(a, 1.35)` shoulder) so the edge reads as blur rather than a crisp anti-aliased line; the interior stays solid inside `radius - featherPx`.
- The circle center follows a critically damped spring (`omega = 12.0 rad/s`) in monitor-local physical pixels. Only the monitor under the cursor gets the circle; the other assigned monitors remain base-only.
- Frames are presented only while the active monitor's target changes or the spring is still moving.
- No `WindowFromPoint`, hover hide, click-through, `WM_NCHITTEST`, or `WM_MOUSEACTIVATE` is used. Icons and app windows are above the background by construction.

If D3D11, DirectComposition, swap-chain, or Progman hosting fails, the exact HRESULT/Win32 error is logged and that overlay is not shown; the Windows wallpaper set by the user remains visible.

## Windows wallpaper

The app never modifies the Windows wallpaper. It never calls `IDesktopWallpaper.SetWallpaper`, `SetPosition`, or `SetBackgroundColor`; the `image-c0.png` character layer is drawn by the DirectComposition overlay instead. The user's wallpaper image, position/fit, and solid background color therefore stay exactly as set while the app runs and after it exits.

Earlier versions saved originals to `%AppData%\ZenlessWallpaper\wallpaper-originals.json` and restored them on Exit. This build neither creates nor restores that file. If it exists from an older version, `--diagnostics` reports it read-only and it can be deleted safely.

## Config, logs, diagnostics

| Item | Location |
|---|---|
| Config | `%AppData%\ZenlessWallpaper\config.json` |
| Legacy wallpaper originals (read-only diagnostic) | `%AppData%\ZenlessWallpaper\wallpaper-originals.json` |
| Logs | `%AppData%\ZenlessWallpaper\logs\app.log` |
| Diagnostics | `%TEMP%\zenless-wallpaper-diagnostics.txt` |
| Wallpaper map | `%TEMP%\zenless-wallpaper-map.txt` |

Shared text-layout example (`overlay.shared.toml` at the library root):

```toml
# Sizes/gaps are 1080p reference px; offsets are physical screen px (positive = down).
nameFontSize = 330
factionFontSize = 485
fontFamily = "Elephant"
letterGap = -7.5
nameOffsetY = 4
factionOffsetY = -7
scrollSpeed = 60
scrollGap = 600
```

`overlay.shared.toml` and each per-character `overlay.toml` are read-only at runtime: the app never rewrites, creates, or migrates them. Edits apply after Settings **Save & Apply** or tray **Reload**.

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

- The desktop background overlay draws both `image-c0.png` and `image-c3.png`, so each assigned monitor has two monitor-sized BGRA swap-chain buffers: roughly **2x15 MB at 1440p** and **2x33 MB at 4K**, plus the two source textures.
- One overlay exists per assigned monitor; all are hosted in the desktop background. Only the monitor under the cursor receives the reveal circle.
- The full-screen triangle, base/reveal sampling, radial gradient, scrolling text, and DirectComposition composition run on the GPU.
- While `scrollSpeed > 0` a frame is presented every tick on every visible overlay, so both text lines scroll continuously. The overlay idles (no presents, last frame retained) only when `scrollSpeed = 0` and no spring/base animation is running.
- When a fullscreen window pauses a monitor, its reveal tick drops to 4 Hz. The scroll phase still advances from absolute wall time, so resuming does not jump or drift.

## Limitations

- Desktop only; no lock screen, UAC/secure desktop, or other user sessions.
- The reveal is part of the desktop background, not a top-level overlay. It requires the Windows 11 `Progman` / `SHELLDLL_DefView` / `WorkerW` child-window stack.
- One overlay exists per assigned monitor; only the monitor under the cursor receives the circle. The other overlays show their base image only.
- If Progman hosting or DirectComposition fails, the overlay is skipped and the Windows wallpaper remains visible.
- Explorer can recreate the desktop windows; re-apply after an Explorer restart if the hosted overlays disappear.
- Display topology changes re-apply the reveal/overlay assignments through the 2-second watchdog; the Windows wallpaper is never touched by that pass.
- The watchdog z-order check is pure/passive every 2 seconds. A repair (re-host and optional WorkerW push) happens only after 3 consecutive failed checks and a 30-second cooldown, so a healthy desktop stack is never touched. `WM_SPAWN_WORKER` is sent only when discovery finds no usable WorkerW at all.
- Windows owns the wallpaper and this app never changes it; the wallpaper stays visible whenever no overlay is hosted.
- Source PNG files are never modified.

## Troubleshooting

- **No characters found** — set the library folder in Settings and click **Rescan**. Confirm each character folder has both `image-c0.png` and `image-c3.png`.
- **No reveal / desktop background not replaced** — run `ZenlessWallpaper.exe --diagnostics` and inspect the `[Wallpaper]` section and logs. The app never changes the Windows wallpaper; if an overlay cannot be hosted, the wallpaper simply stays visible.
- **Windows wallpaper changed while the app runs** — this build never calls `SetWallpaper`, `SetPosition`, or `SetBackgroundColor`. Check for another wallpaper app, Windows slideshow/personalization, or a leftover process from an older version.
- **Reveal mismatched on a mixed-DPI setup** — the shader radius uses the matched monitor's `DpiX/96`; move the cursor once after a display/DPI change to refresh geometry.
- **No reveal / desktop background not replaced** — run `--progman-probe` and inspect `%TEMP%\zenless-progman-probe.txt` plus the log. Hosting or DirectComposition failures skip the overlay; the Windows wallpaper remains.
- **Second instance** — only one GUI instance runs per session.
