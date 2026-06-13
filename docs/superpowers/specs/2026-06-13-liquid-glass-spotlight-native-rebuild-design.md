# Liquid Glass Spotlight — Native Rebuild Design Spec

**Date:** 2026-06-13
**Status:** Approved (brainstorming) — pending implementation plan
**Supersedes:** prior WinUI 3 implementation (committed at `396a1bb`, intentionally removed from the working tree). This is a clean-slate rebuild.

---

## Summary

A macOS 27 (Tahoe / "Liquid Glass") style Spotlight launcher for **Windows 11**,
rebuilt from scratch as a **native C# desktop app with no WinUI 3 framework**.
Summon with a global hotkey, see a single floating **liquid-glass pill**, and on
typing watch it **bloom** into a glass **drawer** that streams an **Ask-AI** answer
(web-search-grounded, with citations) from any **OpenAI-compatible** endpoint.

The defining feature is a **true liquid-glass material**: the live desktop behind
the window is captured and **refracted** through a custom HLSL shader (edge
lensing, chromatic dispersion, blur, saturation, tint, specular rim), not the flat
system acrylic the previous WinUI 3 build used.

## Goals

- A transparent, frameless, always-on-top overlay that reads as floating glass on
  the real desktop — no taskbar/Alt-Tab entry, no window chrome.
- A liquid-glass material that **refracts the live desktop** (real edge lensing),
  matching the macOS 27 reference look 1:1 as closely as Windows allows.
- The pill → drawer **bloom** motion: one continuous Apple-curve morph.
- Streaming **Ask-AI** answers (OpenAI-compatible, web search + citations).
- Global hotkey summon, hide-on-blur, Esc-to-dismiss, instant re-summon.
- Encrypted-at-rest API key (DPAPI); configurable base URL / model / hotkey.
- A pure, unit-tested `Core` library with zero UI dependency.

## Non-Goals (this iteration)

- **App indexing / icon grid / app launching** — explicitly deferred. The
  `QueryRouter` reserves a hook so it can slot in later without reshaping the
  ViewModel. (v1 routes every query to Ask-AI.)
- Speech recognition — the mic glyph is **decorative only**.
- Multi-turn chat history (single-shot Q→A per query).
- macOS / cross-platform support; theming engine; plugin system.

## Key decisions (from brainstorming)

| Topic | Decision |
|-------|----------|
| Target OS | Windows 11 only |
| Framework | **No WinUI 3.** Raw Win32 window hosting the **Windows.UI.Composition** visual layer (sits on DirectComposition internally) |
| Language | **C#**, .NET 8 (`net8.0-windows10.0.19041.0` for the shell; `net8.0` for Core) |
| Code reuse | **Clean slate** — Core rebuilt fresh, mirroring the old project's good factoring but not recovering its source |
| Fidelity strategy | **Native max-fidelity** — refract the *live* desktop (not a frozen snapshot) |
| Backdrop source | **Windows.Graphics.Capture (WGC)** raw, unblurred desktop region → GPU texture each frame; shader does 100% of the look |
| Capture feedback | Overlay sets **`WDA_EXCLUDEFROMCAPTURE`** so it is invisible to its own capture |
| AI provider | **OpenAI-compatible** `/chat/completions`, streaming (NOT Anthropic) |
| AI endpoint | Configurable base URL + model + key; default base `https://api.openai.com/v1`, default a web-search-capable model (user-overridable) |
| Web search | `web_search`-style grounding; citations from message `annotations` (`url_citation`) |
| Activation | Global **Alt+Space** + hide-on-blur + Esc |
| Key storage | `%AppData%\LiquidSpotlight\settings.json`; key **DPAPI-encrypted** at rest |
| v1 scope | **Glass shell + Ask-AI** (app search deferred) |

## Architecture

### Solution layout

```
LiquidSpotlight.sln
├─ src/Spotlight.Core/         # Pure .NET 8 logic, no UI — unit-testable (xUnit)
│  ├─ Ai/                      #   AiClient (OpenAI-compatible SSE stream) + SseParser + citation extraction
│  ├─ Routing/                 #   QueryRouter (v1: everything → Ask AI; app-search hook reserved)
│  ├─ Settings/                #   SettingsModel + SettingsValidator
│  └─ Models/                  #   AiStreamEvent, Citation, RouterResult
├─ src/Spotlight.Shell/        # Native engine + app (net8.0-windows10.0.19041)
│  ├─ Interop/                 #   Win32 P/Invoke: window create, ICompositorDesktopInterop,
│  │                           #   RegisterHotKey/WM_HOTKEY, DPI, SetWindowDisplayAffinity
│  ├─ Composition/             #   CompositorHost, GlassSurface, BloomAnimator
│  ├─ Render/                  #   BackdropSource (WGC live desktop), LiquidGlassEffect (Win2D graph + HLSL)
│  ├─ Shaders/                 #   refraction.hlsl → compiled .cso
│  ├─ Services/                #   HotkeyService, SettingsService (DPAPI)
│  ├─ ViewModels/              #   SpotlightViewModel (debounced query → AI streaming, states)
│  └─ Program.cs               #   message loop, summon/dismiss lifecycle, tray presence
└─ tests/Spotlight.Core.Tests/ # xUnit: SSE/citation parsing, routing, settings validation
```

### Dependencies

- **CsWinRT** — projections for `Windows.UI.Composition`, `Windows.Graphics.Capture`,
  `Windows.Graphics.DirectX.Direct3D11`.
- **Microsoft.Graphics.Win2D** — composition drawing surfaces, built-in effects
  (`GaussianBlurEffect`, `SaturationEffect`), and the custom HLSL `PixelShaderEffect`.
- **Vortice.Windows** — D3D11/DXGI device creation and interop to feed WGC frames
  into Win2D / the composition surface.
- Hand-rolled **Win32 P/Invoke** for windowing, `ICompositorDesktopInterop`, the
  global hotkey, DPI awareness, and `SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)`.

`Spotlight.Core` has **no** Windows/UI dependency and is fully unit-testable on any
.NET 8 runtime. All GPU/Win32 code lives in `Spotlight.Shell` and is verified
manually on Windows 11.

### The rendering engine

1. **Window:** frameless, transparent, always-on-top **tool window** (`WS_EX_TOOLWINDOW`
   + `WS_EX_NOREDIRECTIONBITMAP` for per-pixel alpha; not shown in taskbar/Alt-Tab).
2. **Compositor:** a `Windows.UI.Composition.Compositor` bound to the HWND via
   `ICompositorDesktopInterop.CreateDesktopWindowTarget(hwnd, isTopmost: true)`,
   producing a per-pixel-transparent composited surface tree.
3. **Capture exclusion:** `SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE)`
   so the overlay is invisible to screen capture — prevents the refraction from
   feeding back on itself.
4. **Backdrop source:** `Windows.Graphics.Capture` — a `GraphicsCaptureItem` for the
   monitor (created via `IGraphicsCaptureItemInterop.CreateForMonitor`, no picker),
   `GraphicsCaptureSession.IsBorderRequired = false` where available, frames pumped
   into a D3D11 texture, cropped to the window region (DPI-aware).
5. **Refraction render:** the captured texture flows through a Win2D effect graph
   (see Liquid-glass material) ending in a custom HLSL pixel shader, output onto a
   composition surface owned by each glass `SpriteVisual`.

### Liquid-glass material (per surface: pill and drawer each)

Effect graph fed by the captured backdrop texture, in order:

1. **Refraction / lensing** — custom HLSL `PixelShaderEffect`. A signed-distance
   field of the surface's rounded-rect drives a displacement vector that offsets the
   backdrop sample near the rim (strongest in the last ~12–16px, flat in the center),
   bending light inward like a real glass edge.
2. **Chromatic dispersion** — sample R/G/B at slightly different displacement
   magnitudes along the rim for a faint prismatic fringe.
3. **Blur + saturation** — `GaussianBlurEffect` (~30px) and `SaturationEffect` (~1.5)
   on the refracted result for the vivid frosted look.
4. **Tint gradient (top → bottom):** near-**opaque black at the top edge**, fading to
   progressively more **translucent grey toward the bottom**, so the refracted/blurred
   desktop glows through the lower half. (Matches the macOS 27 reference: dark solid
   top, thin glassy bottom.)
5. **Specular rim:** a single thin bright highlight tracing the **top rim only** — no
   bottom shade. The lower edge is intentionally lighter where the backdrop bleeds
   through, accented by the diagonal light streak the refraction produces.
6. **Drop shadow:** Composition `DropShadow` (blur ~30, dark, offset-Y ~16) per
   surface so each floats independently.

> **Honest limit:** Windows exposes the desktop-behind only through the DWM/WGC path;
> no framework can match Apple's compositor-level refraction exactly. This design
> approximates it convincingly with WGC capture + custom displacement/dispersion +
> blur + specular. It does not promise literal pixel-identical Apple refraction.

### The bloom motion

- **Open (pill → drawer):** one continuous morph — an 18px circle fused under the
  pill grows *simultaneously* in size, vertical offset, and corner-radius into the
  full drawer (~560 × content height, radius 24). Single Apple ease-out
  `cubic-bezier(0.2, 0.7, 0.3, 1)` (Composition cubic-bezier easing, or a tuned
  spring, damping ~0.85, overshoot ≤ ~6px). Duration ~320–400ms.
- **Content:** the streaming answer fades + slides up 4px, starting at ~70% of the
  bloom so it lands as the drawer settles.
- **Collapse (dismiss / cleared query):** the reverse on the same curve, faster
  (~220ms); drawer shrinks back into the pill, then the window hides.
- **Summon:** the pill does a subtle 0.96 → 1 scale spring.
- Pill and drawer are two **independent** floating glass surfaces with a small gap,
  visually joined only during the bloom/collapse transition.

## Ask-AI engine, ViewModel & states

- `Spotlight.Core.Ai.AiClient` calls an OpenAI-compatible `/chat/completions` with
  `stream: true`, parses the SSE token stream, and extracts `web_search` citations
  from the message `annotations` (`url_citation`).
- Defaults: base URL `https://api.openai.com/v1`, a web-search-capable model
  (user-overridable), user-supplied key.
- `SpotlightViewModel` states:
  - **Idle** — pill only.
  - **Streaming** — drawer bloomed, tokens appending live.
  - **Answered** — full answer + numbered citation chips.
  - **Error** — inline message (never a crash).
- Input is debounced (~250ms); **Enter** commits the query. The `QueryRouter`
  currently routes everything to Ask-AI but keeps a reserved hook for future
  app-search so the VM does not need reshaping later.

## Settings, hotkey & lifecycle

- **Hotkey:** global **Alt+Space** via `RegisterHotKey` + `WM_HOTKEY` in the window
  message loop. Summon centers the pill, focuses the input, runs the scale-in spring.
- **Dismiss:** **Esc** or **focus-loss** (hide-on-blur).
- **Settings:** compact flyout from a small gear in the pill — API key, base URL,
  model, hotkey. Stored at `%AppData%\LiquidSpotlight\settings.json`; the key is
  **DPAPI-encrypted** at rest (CurrentUser, `CryptProtectData`/`CryptUnprotectData`
  P/Invoke), never logged.
- **Lifecycle:** the app runs in the background/tray; the window only **shows** on
  summon and **hides** (not closes) on dismiss, so re-summon is instant.

## Error handling

- Missing/invalid API key → friendly inline prompt to open settings.
- Network / HTTP / stream errors → inline message in the drawer; no crash.
- Capture or compositor init failure → fall back to the **host-backdrop-brush**
  material path (see Risks) and log a warning.

## Testing

- **xUnit** in `Spotlight.Core.Tests`:
  - `AiClient` / `SseParser` — SSE token stream + `url_citation` extraction against
    recorded fixture payloads (no live network).
  - `QueryRouter` — v1 routing decisions and the reserved app-search hook.
  - `SettingsValidator` — base-URL / model / key validation.
- All GPU / Win32 / compositor behavior (transparency, capture, hotkey, DPAPI,
  bloom) verified **manually** on Windows 11.

## Risks & mitigations

| Risk | Likelihood | Mitigation |
|------|-----------|------------|
| Per-pixel transparent Win32 + Composition not compositing correctly | Medium | **Verification spike is task #1** (below). Fallback: layered window (`WS_EX_LAYERED`) alpha. |
| WGC capture feedback loop / yellow border / permission prompt | Medium | `WDA_EXCLUDEFROMCAPTURE` on the overlay; `IsBorderRequired = false`; unpackaged-app capture validated in the spike. |
| Custom HLSL refraction won't composite over the captured texture as expected | Medium | Spike runs a trivial pass-through shader first; refraction layered incrementally. |
| Refraction tuning fights the translucent glass and looks muddy | Low | Tier the shader: ship blur+tint+specular if displacement misbehaves; displacement is additive. |
| WGC per-frame texture cost / battery | Low | Only capture while the overlay is visible; pause on dismiss. |

## The verification spike (mandatory first task)

Before building anything else, prove the engine end-to-end on the target machine:

1. Create the transparent, frameless, always-on-top Win32 tool window; confirm
   **per-pixel transparency** renders (nothing opaque behind the glass).
2. Bind the `Compositor` via `ICompositorDesktopInterop`; render a simple rounded
   glass `SpriteVisual`.
3. Get **WGC raw capture** feeding a D3D11 texture, with `WDA_EXCLUDEFROMCAPTURE`
   set — confirm **no feedback loop** and the desktop region is correct.
4. Run a **trivial pass-through HLSL shader** on that texture via Win2D
   `PixelShaderEffect`, output onto the composition surface.

If any leg fails on the user's hardware, fall back to the **host-backdrop-brush**
material (`Compositor.CreateHostBackdropBrush()` + custom shader) **before** building
the rest of the app.

## Open implementation notes

- Confirm a sensible default web-search-capable model string at build time; keep it
  user-overridable since provider availability shifts.
- Decide unpackaged vs MSIX-packaged: WGC border-suppression and some WinRT APIs
  behave differently; the spike clarifies which is needed.
- DPI: capture region and surface geometry must be computed in physical pixels;
  validate on a high-DPI display.
