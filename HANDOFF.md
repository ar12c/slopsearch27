# HANDOFF — Liquid Glass Spotlight (native Windows rebuild)

**To:** the next Claude Opus instance picking up this project.
**From:** the Opus instance that built the rendering engine.
**Date:** 2026-06-14
**Branch:** `feat/native-rebuild` (clean; HEAD `22fd8b8`)

Read this whole file before touching code. It tells you what the project is, what
works, the two hard problems the user wants solved next, *why they're hard*, and
concrete directions for each. There is also a working spec at
`docs/superpowers/specs/2026-06-13-liquid-glass-spotlight-native-rebuild-design.md`
— read it second.

---

## 1. What we're building

A **macOS 27 ("Tahoe" / Liquid Glass) Spotlight** clone for **Windows 11**: a
transparent, frameless, always-on-top overlay that reads as a floating glass pill
on the real desktop. Type into it and it should **bloom** into a glass drawer that
streams an **Ask-AI** answer (OpenAI-compatible, web-search + citations).

The defining feature is a **true liquid-glass material** that **refracts the live
desktop** behind it via a custom shader — not flat acrylic.

The user recreated this from two reference images (a dark "Search or Ask" pill and a
blooming app-grid drawer) plus Apple's Liquid Glass marketing (the "Focus" toggle
screenshot: prismatic rim, lensed/magnified content, specular glints).

### Hard constraints (decided with the user — do not relitigate)
- **No WinUI 3.** Raw Win32 window hosting the **system `Windows.UI.Composition`**
  compositor (via `ICompositorDesktopInterop`). WinUI/Win2D cannot draw the custom
  material onto this compositor (proven — see §6).
- **C# / .NET 8.** `Spotlight.Core` = `net8.0` pure logic; `Spotlight.Shell` =
  `net8.0-windows10.0.19041.0` GPU/Win32.
- **Vortice** (Direct3D11 / Direct2D1 / D3DCompiler 3.8.3) for the GPU effect graph.
  **Win2D is dead** here (binds only to the WinUI compositor — `CS1503`).
- **WGC** (`Windows.Graphics.Capture`) is the backdrop source. Overlay sets
  `WDA_EXCLUDEFROMCAPTURE` to stay out of its own capture.
- **OpenAI-compatible** Ask-AI (NOT Anthropic). Key DPAPI-encrypted at rest.
- v1 scope = **glass shell + Ask-AI**. App indexing / icon grid / launching are
  deferred (the `QueryRouter` reserves a hook).

### User working preferences (important)
- The user writes some messages in Chinese → **respond in Traditional Chinese
  (繁體中文)** when they do (global CLAUDE.md rule).
- The user wants **subagents used** for substantial implementation work, and the spec
  used directly as the plan (skip the formal writing-plans flow).
- Environment forces **context-mode MCP** for large outputs; **Bash only** for
  git/dotnet/navigation; **always author files with native Write/Edit** (never
  echo/heredoc/ctx_execute).
- The user runs the app themselves and reports what they see (subagents/you cannot
  see the screen). Surface the exe and ask. They share screenshots when asked.

---

## 2. Current state — what WORKS (confirmed on the user's hardware)

The rendering engine is real and runs. The user has visually confirmed:
1. **True per-pixel transparency** — only the glass pill draws; desktop shows around it.
2. **Live desktop refraction** — the pill samples and refracts the real desktop behind it.
3. **Correct crop alignment** — what's behind the glass matches that screen region
   (after the Per-Monitor-V2 DPI fix).
4. **Dark-top → translucent-bottom tint** and a top edge highlight.
5. **Edge reflection / lensing is "working"** (user's word) — chromatic dispersion,
   edge bend, specular all render.

### The pipeline (per frame, all on the UI thread today)
```
WM_TIMER (id 2, 16ms)  ->  GlassRenderer.RenderFrame():
  BackdropSource.TryGetLatestTexture()      // WGC monitor capture (polled)
  CopySubresourceRegion -> _cropTex         // crop to the pill's screen rect
  D2D GaussianBlur(σ2) + Saturation(1.5) -> _blurTex   (RT|SRV)
  D3D11 custom pixel-shader pass (RefractionShader.Hlsl):
      sample _blurTex with edge-normal displacement + magnification,
      per-channel chromatic dispersion, specular+sheen, dark-top tint
    -> swapchain backbuffer RTV
  _swapChain.Present(1, None)
  -> bridged to ICompositionSurface -> SpriteVisual in the DesktopWindowTarget
```

### Current tunables (live `public` fields on `GlassRenderer`, no recompile of logic)
`RimWidth=36`, `DispStrength=28`, `ChromaSpread=0.40`, `SpecStrength=0.45`,
`Sheen=0.06`, `LightDir=(-0.6,-0.8)`, tint top α0.30 / bottom α0.05.
Pill size `1200x104` (in `Program.cs`), corner radius cap 40, blur σ2, saturation 1.5.

These were tuned live with the user across several rounds (bigger, clearer, less
white). They are *defaults*, not sacred — keep tuning against screenshots.

---

## 3. The TWO open problems the user wants solved

### PROBLEM A — "It just doesn't have that Apple feel"

The refraction works mechanically but doesn't *read* as Apple Liquid Glass. Param
tweaking has plateaued; this needs **material-model** work, not more number nudging.
What Apple's glass has that we're likely missing, roughly in impact order:

1. **Squircle (superellipse) corners.** Our SDF (`sdRoundRect`) uses circular-arc
   corners. Apple uses continuous-curvature superellipses everywhere. This is subtle
   but a real part of the "feel." Replace the corner term with a superellipse SDF
   (or an approximation: `pow(pow(x,n)+pow(y,n), 1/n)` with n≈5).

2. **Content-adaptive tint / vibrancy.** Apple's glass adjusts its tint to the
   luminance behind it to stay legible — darkens over bright content, lightens over
   dark. Right now tint is a fixed gradient. Sample the blurred backdrop luminance and
   modulate `tintA`/brightness. This "aliveness" is a big chunk of the feel.

3. **Lit 3D bevel, not a flat sheen.** The rim should look like a rounded glass bead
   lit by an environment: a *gradient* of brightness around the rim (bright where it
   faces light, dark opposite), plus a thin bright top inner-edge line and a soft
   inner shadow for thickness. Today the specular is a single dot product; make it an
   environment-ish ramp around the full rim, and add an inner highlight band.

4. **Proper height-field refraction.** Model the glass as a height field (flat
   plateau in the center, rounded bevel falling at the edges); refract using the
   *gradient of that height field* as the surface normal (Snell-ish offset ∝ slope).
   This gives a more physical lens than the current "displace along SDF normal by an
   edge factor." The center should be near-1:1 (clear), the bevel ring strongly bent.

5. **Outer drop shadow.** Spec calls for a Composition `DropShadow` (blur ~30, dark,
   offset-Y ~16) so the pill floats. Not implemented yet. Easy win, adds a lot.

6. **Subtle inner shadow / edge darkening** just inside the rim for glass thickness.

Suggested approach: spin up a **subagent** to iterate the shader (`RefractionShader.cs`
is a self-contained HLSL string; `GlassRenderer` compiles it at runtime, so iteration
is fast). Tackle #1, #2, #3, #5 first — highest feel-per-effort. Keep everything as
tunable cbuffer fields. **Always** hand the exe back to the user for a screenshot
between iterations; do not trust your own judgement on "feel" — you can't see it.

> Reference target: the Apple "Liquid Glass … reflects and refracts what's beneath it
> in real time" Focus-pill screenshot the user shared. Prismatic edge, magnified
> lensed content, bright specular catch, near-clear center.

### PROBLEM B — Live-background **latency** (and jank)

When the user moves a window behind the glass, the refracted content **lags** the real
desktop. Causes, and what to do:

1. **WM_TIMER polling.** Today rendering is driven by `WM_TIMER` at 16ms. `WM_TIMER`
   is the lowest-priority message, coalesces, and has ~15.6ms granularity → jittery,
   not vsync-aligned, and adds latency. **Fix:** switch to WGC `FrameArrived` so we
   render the instant a frame is ready. Use
   `Direct3D11CaptureFramePool.CreateFreeThreaded(...)` and render on the arrival
   callback. **Threading caveat:** the D3D11 immediate context is not thread-safe —
   either (a) render entirely on the arrival thread (only that thread touches the
   context after init), or (b) run a dedicated render thread with its own
   DispatcherQueue and marshal frames to it. Option (a) is simplest; the composition
   surface bridge is thread-affine to the compositor's thread, so verify the
   `SpriteVisual`/surface update path is safe or do the Present on the arrival thread
   and let DWM composite (it should be fine — the swapchain is independent).

2. **Swapchain frame latency.** Create the composition swapchain with
   `DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT`, call `SetMaximumFrameLatency(1)`,
   and wait on `GetFrameLatencyWaitableObject()` before rendering. Cuts buffered-frame
   latency. (Today: BufferCount 2, flip-sequential, no waitable object.)

3. **Inherent WGC latency.** WGC always hands you a frame that is already 1–3 frames
   old. You **cannot** fully eliminate this with a capture-based approach. Be honest
   with the user about this.

4. **THE FUNDAMENTAL TRADEOFF (make sure the user understands this).**
   - **Custom shader refraction REQUIRES capturing the backdrop** → unavoidable
     capture latency. This is the only way to get true per-pixel refraction /
     chromatic dispersion / lensing.
   - **Zero-latency live backdrop** is only available via OS-composited brushes
     (`Compositor.CreateHostBackdropBrush()` / `TryCreateBlurredWallpaperBackdropBrush`)
     — the DWM blends them live with no capture and no latency — **but you cannot run a
     custom shader on them.** You'd get blur+tint only, not refraction.
   - **Possible hybrid worth proposing:** use the OS host-backdrop brush (live, no
     latency) for the *flat center* of the glass, and overlay only a thin shader-driven
     *rim* (the bevel refraction + chromatic fringe + specular) as a separate sprite.
     The center is then zero-latency; only the small rim band uses captured refraction,
     so its lag is far less noticeable. This may give the best perceived result. Discuss
     with the user before committing — it's an architecture change.

Suggested approach for B: do #1 + #2 first (biggest, contained wins), measure with the
user, then decide whether the hybrid (#4) is worth it.

---

## 4. What is NOT built yet (remaining v1 scope)

These are pending tasks (#10 partially done, #11 not started):

- **Bloom motion** — pill → drawer morph. One continuous Apple-curve
  `cubic-bezier(0.2,0.7,0.3,1)`, ~320–400ms; an 18px circle grows in size + offset +
  corner-radius into the drawer (~560×content, radius 24); content fades/slides up at
  ~70% of the bloom; collapse reverse ~220ms; summon pill 0.96→1 scale spring. Pill and
  drawer are two independent glass surfaces. (Composition has `CreateScalarKeyFrameAnimation`
  / `CreateCubicBezierEasingFunction` — use the same `GlassRenderer` material for the
  drawer surface.)
- **App lifecycle + UI wiring** (Task #11):
  - `HotkeyService` — global **Alt+Space** via `RegisterHotKey` + `WM_HOTKEY` in the
    existing message loop.
  - `SettingsService` — `%AppData%\LiquidSpotlight\settings.json`, API key
    **DPAPI-encrypted** (`CryptProtectData`/`CryptUnprotectData` P/Invoke). Model:
    `Spotlight.Core.Settings.SettingsModel` (already exists, validated by
    `SettingsValidator`).
  - `SpotlightViewModel` — states Idle / Streaming / Answered / Error; ~250ms debounce;
    Enter commits; wires `QueryRouter` → `IAiClient.StreamAsync` (Core, **done + tested**)
    into the drawer.
  - **Text input** (there is no text rendering / input box yet — the pill is purely a
    visual surface today), streaming answer text, citation chips.
  - Summon/dismiss lifecycle: show on hotkey, **hide** (not close) on Esc / focus-loss,
    instant re-summon; tray presence; pause capture while hidden (also helps battery).

`Spotlight.Core` is **complete and unit-tested (21 xUnit tests passing)**: `AiClient`
(OpenAI-compatible SSE streaming + `url_citation` extraction), `SseParser`,
`QueryRouter`, `SettingsValidator`, `SettingsModel`. Do not rebuild it; wire it in.

---

## 5. File map (where everything is)

```
src/Spotlight.Core/                      # net8.0, pure logic, DONE + tested
  Ai/        AiClient.cs, SseParser.cs, IAiClient.cs, AiEndpoint.cs
  Routing/   QueryRouter.cs
  Settings/  SettingsModel.cs, SettingsValidator.cs
  Models/    AiStreamEvent.cs, Citation.cs, RouterResult.cs
tests/Spotlight.Core.Tests/              # 21 xUnit tests, all passing

src/Spotlight.Shell/                     # net8.0-windows10.0.19041.0, GPU/Win32
  Program.cs                 # entry; SetProcessDpiAwarenessContext FIRST; pill size here
  Composition/CompositorHost.cs  # transparent Win32 window + system Compositor + timers
  Render/BackdropSource.cs   # WGC monitor capture on the SHARED D3D11 device (polled)
  Render/GlassRenderer.cs    # the engine: device, swapchain, D2D blur, shader pass, tunables
  Render/RefractionShader.cs # the HLSL (const string, compiled at runtime) — Problem A lives here
  Interop/Win32.cs           # all P/Invoke + COM interop interfaces
```

Key internals you'll touch:
- `RefractionShader.Hlsl` — the material. `cbuffer Params` layout MUST stay in lockstep
  with `GlassRenderer.RefractionParams` (16-byte register packing; there are explicit
  `_pad0/_pad1` fields — keep them aligned if you add params).
- `GlassRenderer.RenderFrame()` — per-frame pipeline. `_cropTex`/`_blurTex` are
  `RenderTarget|ShaderResource` B8G8R8A8, reused across frames; `_blurSrv` cached.
- `BackdropSource.TryGetLatestTexture()` — currently polled via `TryGetNextFrame`.
  This is where Problem B #1 (switch to FrameArrived) happens.
- `CompositorHost` — timer id 1 = auto-close (8s, remove for real use), id 2 = render.

---

## 6. Build / run / verify

```bash
# Build (use Bash — it has network for NuGet; the ctx_execute sandbox does NOT)
cd "C:/Users/okemo/Desktop/Projects/Apple macOS 27 spotlight animation with ask ai"
dotnet build src/Spotlight.Shell/Spotlight.Shell.csproj -c Debug -p:Platform=x64

# Run (auto-closes after ~8s today)
src/Spotlight.Shell/bin/x64/Debug/net8.0-windows10.0.19041.0/LiquidSpotlight.exe

# Core tests
dotnet test tests/Spotlight.Core.Tests/Spotlight.Core.Tests.csproj
```
You **cannot see the screen**. Verify mechanically: 0 build errors, exit 0, and the
`[GlassRenderer]`/`[CompositorHost]`/`[BackdropSource]` console logs (shader compiled,
frames captured WxH, frames presented N, no HRESULT exceptions). For anything visual,
ask the user to run it and screenshot.

---

## 7. Gotchas already paid for (don't rediscover these)

- **NuGet feed is filtered.** `Vortice.Windows` umbrella + `Vortice.DCommon` 404. Use
  the component packages (`Vortice.Direct3D11/Direct2D1/D3DCompiler` 3.8.3) which are
  present. The `ctx_execute` sandbox has **no network** — restore/build via **Bash**.
- **DPI:** process is **Per-Monitor-V2 aware** (`SetProcessDpiAwarenessContext` is the
  FIRST call in `Main`). Window geometry and the WGC crop are in **physical pixels** and
  must stay that way, or the refraction crop misaligns on scaled displays. (This was a
  real bug; it's fixed — don't undo it.)
- **Two `AlphaMode` types:** `Vortice.DXGI.AlphaMode` (swapchain) vs
  `Vortice.DCommon.AlphaMode` (D2D bitmaps). `PixelFormat`/`BitmapProperties1` live in
  `Vortice.DCommon`. `SwapChainDescription1.Width/Height` are `uint` (cast).
- **Compositor interop:** `compositor.As<ICompositorDesktopInterop>()` /
  `As<ICompositorInterop>()` (WinRT.CastExtensions) get the COM interfaces;
  `MarshalInspectable<T>.FromAbi(ptr)` for WinRT objects, `MarshalInterface<T>.FromAbi`
  for plain COM; `Marshal.Release` the raw ptr after.
- **Premultiplied alpha everywhere** (swapchain + D2D + shader output `rgb*a`), or
  transparency composites wrong.
- **`CreateWindowEx` by class name fails** (GetLastError 1407) — register the class and
  pass the **atom** (`CreateWindowExAtom`). Root the `WndProc` delegate against GC.
- **`yield` cannot be in a `catch`** (CS1631) — capture to a local, yield after.
- **DispatcherQueue must exist before `new Compositor()`** (created on the UI thread,
  `DQTYPE_THREAD_CURRENT`).
- **Win2D / WinUI compositor:** confirmed incompatible with the system
  `Windows.UI.Composition` we host (CS1503). Do not try to reintroduce it.

---

## 8. Recommended order of attack

1. **Quick win:** add the Composition `DropShadow` (Problem A #5) — small, high feel.
2. **Problem B #1+#2:** FrameArrived rendering + waitable swapchain (latency). Measure
   with the user.
3. **Problem A #1+#2+#3:** superellipse corners, content-adaptive tint, lit bevel rim —
   iterate the shader with a subagent, screenshot every round. Decide with the user
   whether the **hybrid host-backdrop center** (B #4) is worth pursuing for latency.
4. Then move to the deferred scope: **bloom morph**, then **hotkey + settings +
   ViewModel + text input + Ask-AI wiring** (Core is ready).

Keep commits small and on `feat/native-rebuild`. Commit message footer:
`Co-Authored-By: Claude Opus 4.8 <noreply@anthropic.com>`.

Good luck. The hard part (transparent window + system compositor + GPU→composition
surface bridge + live capture + custom shader) is **done and proven**. What remains is
making it *feel* right and *low-latency*, then wiring the app around it.
