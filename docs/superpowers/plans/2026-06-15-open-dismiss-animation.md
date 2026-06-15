# Open / Dismiss Animation Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Animate the Spotlight overlay open (scale 1.2→1 + opacity fade-in) and dismiss (gaussian blur + opacity fade-out), replacing the current instant show/hide.

**Architecture:** Scale + opacity are driven by Windows.UI.Composition KeyFrame animations on the existing center-anchored `glass` `SpriteVisual` (compositor thread). The gaussian blur is driven by the app's own D2D/D3D11 present path: during dismiss only, the shader+overlay render into an offscreen texture, then a D2D `GaussianBlur` (σ ramped by a dismiss clock in the render tick) draws that into the backbuffer. When not dismissing the present path is byte-for-byte unchanged.

**Tech Stack:** C# / .NET 8 (net8.0-windows), Windows.UI.Composition, Vortice (Direct3D11 / Direct2D1), existing `SpringEvaluator` easing.

**Reference:** `docs/superpowers/specs/2026-06-15-open-dismiss-animation-design.md`

---

## A note on testing for this plan

These changes live entirely in GPU (Direct2D/Direct3D11) and Windows.UI.Composition / Win32 code paths, which cannot be unit-tested in this repo (no GPU/compositor in the test host, and the overlay is `WDA_EXCLUDEFROMCAPTURE` so it can't be screenshotted programmatically). The only pure timing math reused here is `SpringEvaluator.Value`, which already has deterministic tests in `tests/Spotlight.Core.Tests`. So verification per task is: **(1) the project compiles, (2) manual confirmation via Alt+Space**, per project convention (see memory: "Overlay manual verify").

**Build note (memory: "Shell DLL lock on build"):** a full-solution build fails with MSB3027 while the app is running. Build the Shell project alone, and stop any running instance first. Use:

```
dotnet build "src/Spotlight.Shell/Spotlight.Shell.csproj" -c Debug
```

The built exe is `LiquidSpotlight.exe` under `src/Spotlight.Shell/bin/Debug/...` (memory: "Build output paths" — beware the stale copy in `bin/x64/Debug`; run the one you just built).

---

## File structure

- **`src/Spotlight.Shell/Render/GlassRenderer.cs`** — add the offscreen "compose" texture (RTV + D2D target), a dedicated dismiss `GaussianBlur` effect, a public `DismissBlurSigma` setter, the dismiss branch in `DrawLiveGlass`, and disposal. (Task 1)
- **`src/Spotlight.Shell/Composition/CompositorHost.cs`** — keep a reference to the `glass` visual + set its `CenterPoint`; add animation constants + easing/animation helpers; start the open animation in `Summon`; add `BeginDismiss`/`FinalizeHide`, reroute the dismiss triggers, and ramp σ + finalize from the render tick. (Tasks 2–3)

No new files; both are existing focused classes that own exactly these responsibilities.

---

## Task 1: GlassRenderer — offscreen compose + dismiss gaussian blur pass

**Files:**
- Modify: `src/Spotlight.Shell/Render/GlassRenderer.cs`

This task adds a blur path with **zero effect on the non-dismiss hot path**. `DismissBlurSigma` defaults to 0; while it is ≤ a small epsilon, `DrawLiveGlass` behaves exactly as today.

- [ ] **Step 1: Add the offscreen compose fields + dismiss blur effect field**

In the field-declaration region near the other private textures (after `_backbufferTarget` at line 57, and near `_blur`/`_saturation` at lines 89–90), add:

```csharp
// ---- Dismiss blur pass (offscreen) ---------------------------------------
// During the dismiss animation only, the shader + overlay render into _composeTex
// instead of straight to the backbuffer; a D2D GaussianBlur then draws _composeTex
// into the backbuffer at the current σ. While DismissBlurSigma <= epsilon the
// present path is unchanged (shader writes the backbuffer directly).
private ID3D11Texture2D? _composeTex;            // full composite (RT|SRV)
private ID3D11RenderTargetView? _composeRtv;     // RTV over _composeTex (shader pass dest)
private D2D.ID2D1Bitmap1? _composeTarget;        // D2D target over _composeTex (overlay dest + blur input)
private D2DEffects.GaussianBlur? _dismissBlur;   // blurs _composeTarget -> backbuffer on dismiss
```

- [ ] **Step 2: Add the public `DismissBlurSigma` property**

Next to the other public render-state properties (e.g. near `SettingsMode` / `Surface`), add:

```csharp
/// <summary>
/// Gaussian σ (px) for the whole-overlay dismiss blur. 0 (the default) means "not
/// dismissing" — the present path writes the backbuffer directly with no extra cost.
/// The host ramps this 0 → ~12 over the dismiss animation. See the open/dismiss design spec.
/// </summary>
public float DismissBlurSigma { get; set; }
```

- [ ] **Step 3: Create the compose resources at init**

Add a method and call it from `Initialize` right after `CreateEffectGraph();` (line 409):

```csharp
        CreateEffectGraph();
        CreateDismissBlurResources();
```

```csharp
/// <summary>
/// Creates the offscreen composite texture (RTV + D2D target) and the dedicated GaussianBlur
/// used only during the dismiss animation. Built once; the blur's input is the compose target
/// (stable for the renderer's lifetime), so per-frame work is just setting σ and DrawImage.
/// </summary>
private void CreateDismissBlurResources()
{
    var texDesc = new Texture2DDescription
    {
        Width = (uint)_width,
        Height = (uint)_height,
        MipLevels = 1,
        ArraySize = 1,
        Format = Format.B8G8R8A8_UNorm,
        SampleDescription = new SampleDescription(1, 0),
        Usage = ResourceUsage.Default,
        BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
        CPUAccessFlags = CpuAccessFlags.None,
        MiscFlags = ResourceOptionFlags.None,
    };
    _composeTex = _d3dDevice!.CreateTexture2D(texDesc);
    _composeRtv = _d3dDevice!.CreateRenderTargetView(_composeTex);

    var bmpProps = new D2D.BitmapProperties1
    {
        PixelFormat = new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
        DpiX = 96f,
        DpiY = 96f,
        BitmapOptions = D2D.BitmapOptions.Target,
    };
    using (var composeSurf = _composeTex.QueryInterface<IDXGISurface>())
        _composeTarget = _d2dContext!.CreateBitmapFromDxgiSurface(composeSurf, bmpProps);

    // The blur reads the compose target and is drawn into the backbuffer during dismiss.
    _dismissBlur = new D2DEffects.GaussianBlur(_d2dContext!) { StandardDeviation = 0f };
    _dismissBlur.SetInput(0, _composeTarget, true);

    Log($"Dismiss blur resources created ({_width}x{_height}; compose RT|SRV + GaussianBlur).");
}
```

- [ ] **Step 4: Branch `DrawLiveGlass` to the offscreen+blur path while dismissing**

In `DrawLiveGlass`, replace the current steps 3–4 (lines 793–801, the `RunShaderPass(_backbufferRtv!)` / `DrawOverlay(_backbufferTarget!)` block) with:

```csharp
        // 3+4. Composite (refraction shader + foreground overlay). While dismissing, render
        //      into the offscreen compose target and gaussian-blur it into the backbuffer;
        //      otherwise write the backbuffer directly (unchanged hot path).
        bool dismiss = DismissBlurSigma > 0.05f && _shaderReady && _composeTarget is not null;

        if (dismiss)
        {
            RunShaderPass(_composeRtv!);      // refraction -> _composeTex
            DrawOverlay(_composeTarget!);     // text/caret/rows/settings -> _composeTex

            var ctx = _d2dContext!;
            _dismissBlur!.StandardDeviation = DismissBlurSigma;
            ctx.Target = _backbufferTarget!;
            ctx.BeginDraw();
            ctx.Clear(new Color4(0f, 0f, 0f, 0f));
            ctx.DrawImage(_dismissBlur.Output, D2D.InterpolationMode.Linear, D2D.CompositeMode.SourceCopy);
            ctx.EndDraw();
            ctx.Target = null;
        }
        else
        {
            // 3. Custom refraction pass writes the swapchain backbuffer directly.
            if (_shaderReady)
                RunShaderPass(_backbufferRtv!);
            else
                DrawLegacyComposite(); // shader compile failed -> safe D2D fallback

            // 4. Foreground (text + caret + mic) composited over the glass via D2D.
            DrawOverlay(_backbufferTarget!);
        }

        _drawnOnce = true;
```

(Note: when the shader failed to compile, dismiss falls back to the unblurred legacy composite — an accepted degradation for the rare no-shader path.)

- [ ] **Step 5: Dispose the new resources**

In `Dispose()` (near the `_blur?.Dispose();` at line 1294 and the `_blurTarget`/`_blurTex` disposals), add:

```csharp
        _dismissBlur?.Dispose();
        _composeTarget?.Dispose();
        _composeRtv?.Dispose();
        _composeTex?.Dispose();
```

- [ ] **Step 6: Build**

Run:
```
dotnet build "src/Spotlight.Shell/Spotlight.Shell.csproj" -c Debug
```
Expected: `Build succeeded`. (Stop any running `LiquidSpotlight.exe` first — memory: DLL lock.)

- [ ] **Step 7: Commit**

```bash
git add src/Spotlight.Shell/Render/GlassRenderer.cs
git commit -m "feat(render): offscreen compose + dismiss gaussian blur pass"
```

---

## Task 2: CompositorHost — open animation (scale 1.2→1 + opacity fade-in)

**Files:**
- Modify: `src/Spotlight.Shell/Composition/CompositorHost.cs`

- [ ] **Step 1: Keep a reference to the glass visual + set its scale pivot**

In `BuildVisualTree` (lines 643–669), the `glass` `SpriteVisual` is currently local. Add a field for it and set `CenterPoint` so Composition scales it about its center (Scale pivots on `CenterPoint`, which defaults to the top-left — `AnchorPoint` does not affect it).

Add a field near the other Composition fields (e.g. after `_glassRenderer` at line 48):

```csharp
private SpriteVisual? _glassVisual;   // the single composited glass surface; open/dismiss animate its Scale/Opacity
```

In `BuildVisualTree`, after `glass.Size = new Vector2(width, height);` (line 650), add:

```csharp
        glass.CenterPoint = new Vector3(width * 0.5f, height * 0.5f, 0f); // scale about the visual centre
```

and after `root.Children.InsertAtTop(glass);` (line 667) add:

```csharp
        _glassVisual = glass;
```

- [ ] **Step 2: Add animation constants**

Add a constants block near the existing morph durations (after `CollapseDur` at line 156):

```csharp
    // ===================== Open / dismiss animation (spec 2026-06-15) =====================
    // Open: the whole overlay scales 1.2 -> 1 (Spring overshoot) and fades opacity 0 -> 1.
    // Dismiss: it gaussian-blurs (σ 0 -> max) and fades opacity 1 -> 0; scale stays 1.
    private const float OpenScaleFrom    = 1.2f;   // entrance scale (settles to 1.0)
    private const float OpenScaleDur     = 0.34f;  // scale spring duration (s)
    private const float OpenOpacityDur   = 0.12f;  // opacity fade-in duration (s)
    private const float DismissDur       = 0.24f;  // opacity fade-out + blur ramp duration (s)
    private const float DismissBlurSigma = 12f;    // peak gaussian σ at end of dismiss (px)
```

- [ ] **Step 3: Add the open-animation helper**

Add these methods to `CompositorHost` (place them near `Summon`/`Hide`):

```csharp
    /// <summary>
    /// Starts the open animation on the glass visual: scale <see cref="OpenScaleFrom"/> → 1 with
    /// the Spring overshoot curve, and opacity 0 → 1 (ease-out). On a fresh summon the start values
    /// are seeded explicitly; on a re-summon mid-dismiss they animate from wherever the fade reached.
    /// </summary>
    private void StartOpenAnimation(bool fromHidden)
    {
        if (_compositor is null || _glassVisual is null)
            return;

        if (fromHidden)
        {
            _glassVisual.Scale = new Vector3(OpenScaleFrom, OpenScaleFrom, 1f);
            _glassVisual.Opacity = 0f;
        }

        // Scale: Spring = cubic-bezier(.32,1.35,.5,1) (overshoot y > 1 is allowed).
        var spring = _compositor.CreateCubicBezierEasingFunction(new Vector2(0.32f, 1.35f), new Vector2(0.50f, 1.0f));
        var scaleAnim = _compositor.CreateVector3KeyFrameAnimation();
        scaleAnim.InsertKeyFrame(1f, Vector3.One, spring);
        scaleAnim.Duration = TimeSpan.FromSeconds(OpenScaleDur);
        _glassVisual.StartAnimation("Scale", scaleAnim);

        // Opacity: ease-out = cubic-bezier(0,0,.58,1).
        var easeOut = _compositor.CreateCubicBezierEasingFunction(new Vector2(0f, 0f), new Vector2(0.58f, 1.0f));
        var opacityAnim = _compositor.CreateScalarKeyFrameAnimation();
        opacityAnim.InsertKeyFrame(1f, 1f, easeOut);
        opacityAnim.Duration = TimeSpan.FromSeconds(OpenOpacityDur);
        _glassVisual.StartAnimation("Opacity", opacityAnim);
    }
```

- [ ] **Step 4: Wire the open animation into `Summon`**

`Summon` currently early-returns when `_visible`. Allow it to proceed when a dismiss is in flight (so re-summon cancels the fade), and start the open animation. Edit `Summon` (lines 308–334):

Replace the guard:
```csharp
        if (_visible)
            return;
```
with:
```csharp
        // Allow a re-summon to interrupt an in-flight dismiss (cancel the fade, animate back in).
        if (_visible && !_dismissing)
            return;
        bool wasHidden = !_visible;
```

Then, immediately after `_glassRenderer?.ResumeCapture();` (line 324) add the line that cancels any dismiss blur so the next frame is sharp:
```csharp
        _dismissing = false;
        if (_glassRenderer is not null) _glassRenderer.DismissBlurSigma = 0f;
```

And at the END of `Summon` (after the `Log(...)` on line 333) add:
```csharp
        StartOpenAnimation(wasHidden);
```

(`_dismissing` is the field added in Task 3 — Task 2 references it; add the field declaration now, see Step 5, so the project compiles.)

- [ ] **Step 5: Add the dismiss-state fields (used in Step 4 and Task 3)**

Add near the animation constants:
```csharp
    private bool _dismissing;        // true while the dismiss blur+fade is running (window still shown)
    private float _dismissStartSec;  // _animClock seconds when the dismiss began
```

- [ ] **Step 6: Build**

Run:
```
dotnet build "src/Spotlight.Shell/Spotlight.Shell.csproj" -c Debug
```
Expected: `Build succeeded`.

- [ ] **Step 7: Manual verify the open animation**

Launch the freshly built `LiquidSpotlight.exe`. Press Alt+Space (or use the tray "Summon"). Expected: the overlay pops in — scales down from slightly larger (1.2) to normal with a subtle spring overshoot, while fading in. (Dismiss is still instant until Task 3.) Ask the user to confirm the open feel.

- [ ] **Step 8: Commit**

```bash
git add src/Spotlight.Shell/Composition/CompositorHost.cs
git commit -m "feat(shell): open animation (scale 1.2->1 + opacity fade-in)"
```

---

## Task 3: CompositorHost — dismiss animation (blur + opacity fade-out) + finalize

**Files:**
- Modify: `src/Spotlight.Shell/Composition/CompositorHost.cs`

- [ ] **Step 1: Split `Hide` into `BeginDismiss` + `FinalizeHide`**

Replace the current `Hide()` method (lines 362–378) with the two methods below. `BeginDismiss` starts the fade and keeps the window visible + capture running; `FinalizeHide` (the old instant-hide body) runs when the dismiss clock completes.

```csharp
    /// <summary>
    /// Begins the dismiss animation: starts the opacity fade-out (Composition) and the gaussian
    /// blur ramp (render pipeline, ramped from RenderTick), while keeping the window SHOWN and
    /// capture running. <see cref="FinalizeHide"/> performs the actual SW_HIDE when the clock
    /// completes. No-op if not visible or already dismissing.
    /// </summary>
    private void BeginDismiss()
    {
        if (!_visible || _dismissing)
            return;

        _dismissing = true;
        _dismissStartSec = (float)_animClock.Elapsed.TotalSeconds;

        // Cancel any in-flight Ask-AI stream now (same as the old Hide()); the card freezes under
        // the whole-overlay blur+fade rather than running its own collapse.
        _viewModel.Cancel();

        // Opacity 1 -> 0 (ease-in-out = cubic-bezier(.42,0,.58,1)). The blur σ ramps in RenderTick.
        if (_compositor is not null && _glassVisual is not null)
        {
            var easeInOut = _compositor.CreateCubicBezierEasingFunction(new Vector2(0.42f, 0f), new Vector2(0.58f, 1.0f));
            var fade = _compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(1f, 0f, easeInOut);
            fade.Duration = TimeSpan.FromSeconds(DismissDur);
            _glassVisual.StartAnimation("Opacity", fade);
        }
        Log("Overlay dismiss started (blur + opacity fade).");
    }

    /// <summary>Completes a dismiss: hides the window (SW_HIDE), pauses capture, clears transient
    /// state, and resets the morph machine so the next summon is fresh. Called when the dismiss
    /// clock completes (from <see cref="UpdateDismiss"/>).</summary>
    private void FinalizeHide()
    {
        Win32.ShowWindow(_hwnd, Win32.SW_HIDE);
        _glassRenderer?.PauseCapture();
        if (_glassRenderer is not null) _glassRenderer.DismissBlurSigma = 0f;
        _viewModel.Cancel();
        if (_mouseMode != MouseMode.None) { Win32.ReleaseCapture(); _mouseMode = MouseMode.None; }
        _answerSel = null;
        _dismissing = false;
        _visible = false;
        Log("Overlay hidden (SW_HIDE; capture paused).");
    }
```

- [ ] **Step 2: Add the per-tick dismiss updater**

Add this method (place near `UpdateBodyGeometry`):

```csharp
    /// <summary>
    /// Ramps the dismiss gaussian σ from the dismiss clock and finalizes the hide when the
    /// animation completes. Runs once per render tick (before RenderFrame) while dismissing.
    /// </summary>
    private void UpdateDismiss()
    {
        if (!_dismissing || _glassRenderer is null)
            return;

        float elapsed = (float)_animClock.Elapsed.TotalSeconds - _dismissStartSec;
        // σ 0 -> max, ease-in-out (same curve as the opacity fade).
        _glassRenderer.DismissBlurSigma =
            SpringEvaluator.Value(0f, DismissBlurSigma, elapsed, DismissDur, Curve.EaseInOut);

        if (elapsed >= DismissDur)
            FinalizeHide();
    }
```

- [ ] **Step 3: Call `UpdateDismiss` before the frame is drawn**

In `RenderTick`, the σ must be set on the renderer before `RenderFrame`. Add the call immediately after `UpdateBodyGeometry();` (line 719):

```csharp
        UpdateBodyGeometry();
        UpdateDismiss();
```

- [ ] **Step 4: Reroute the three dismiss triggers from `Hide()` to `BeginDismiss()`**

There are three call sites that currently call `Hide()`:
- `Toggle()` (line 383)
- `WM_KEYDOWN` Esc handler (line 1378)
- `WM_ACTIVATE` WA_INACTIVE handler (line 1453)

Edit each:

`Toggle()` — also make a toggle interrupt an in-flight dismiss by re-summoning:
```csharp
    private void Toggle()
    {
        if (_visible && !_dismissing) BeginDismiss();
        else Summon();
    }
```

Esc handler (line 1376–1380) — change `Hide();` to `BeginDismiss();`:
```csharp
                if (vk == Win32.VK_ESCAPE)
                {
                    BeginDismiss();
                    return IntPtr.Zero;
                }
```

WM_ACTIVATE handler (line 1451–1455) — change `Hide();` to `BeginDismiss();`:
```csharp
                if (((int)wParam & 0xFFFF) == Win32.WA_INACTIVE)
                {
                    BeginDismiss();
                    return IntPtr.Zero;
                }
```

- [ ] **Step 5: Update the `WM_CLOSE` handler (it also called `Hide`)**

`WM_CLOSE` (lines 1473–1480) calls `Hide()` when visible. An external close should tear down, not animate. Change it to finalize immediately so a logoff/taskkill path never waits on an animation:
```csharp
            case Win32.WM_CLOSE:
                if (_visible) { _dismissing = false; FinalizeHide(); }
                else Win32.DestroyWindow(hWnd);
                return IntPtr.Zero;
```

- [ ] **Step 6: Build**

Run:
```
dotnet build "src/Spotlight.Shell/Spotlight.Shell.csproj" -c Debug
```
Expected: `Build succeeded`.

- [ ] **Step 7: Manual verify the dismiss animation**

Launch the freshly built `LiquidSpotlight.exe`. Summon with Alt+Space, then dismiss three ways and confirm each blurs + fades out smoothly over ~0.24s before disappearing:
1. Press **Esc**.
2. Summon again, then **click another window** (focus loss).
3. Summon again, then press **Alt+Space** (toggle off).
Also: summon, start a dismiss, then immediately press Alt+Space again — confirm it cancels the fade and animates back in sharp (no stuck blur). Ask the user to confirm the dismiss feel.

- [ ] **Step 8: Commit**

```bash
git add src/Spotlight.Shell/Composition/CompositorHost.cs
git commit -m "feat(shell): dismiss animation (gaussian blur + opacity fade-out)"
```

---

## Task 4: Calibration pass (manual)

**Files:**
- Modify (likely): `src/Spotlight.Shell/Composition/CompositorHost.cs` (the constants from Task 2 Step 2), and possibly `DismissBlurSigma` peak.

- [ ] **Step 1: Tune to taste**

With the user, adjust `OpenScaleFrom` / `OpenScaleDur` / `OpenOpacityDur` / `DismissDur` / `DismissBlurSigma` from the running app until the feel is right. These are isolated constants; rebuild + re-verify via Alt+Space after each change.

- [ ] **Step 2: Commit the tuned values (if changed)**

```bash
git add src/Spotlight.Shell/Composition/CompositorHost.cs
git commit -m "tune(shell): open/dismiss animation timings"
```

---

## Self-review

**Spec coverage:**
- Open scale 1.2→1 → Task 2 Step 3 (`scaleAnim`, `OpenScaleFrom`, Spring). ✓
- Open opacity fade-in → Task 2 Step 3 (`opacityAnim`). ✓
- Dismiss gaussian blur → Task 1 (offscreen + D2D `GaussianBlur`) + Task 3 Step 2 (σ ramp). ✓
- Dismiss opacity →0 → Task 3 Step 1 (`fade`). ✓
- Keep visible + capture during dismiss; SW_HIDE after → Task 3 Step 1/2 (`BeginDismiss`/`FinalizeHide`). ✓
- Re-summon mid-dismiss cancels → Task 2 Step 4 (guard + `_dismissing=false`) and Toggle (Task 3 Step 4). ✓
- No scale on dismiss → only opacity+σ animated in Task 3; scale untouched. ✓
- Unchanged hot path when not dismissing → Task 1 Step 4 (`else` branch is the original code). ✓
- Card morph untouched → no edits to `EvaluatePhase`/`UpdateBodyGeometry` morph logic. ✓

**Placeholder scan:** No TBD/"handle appropriately"; every code step shows full code. ✓

**Type/name consistency:** `_glassVisual` (SpriteVisual), `_dismissing`/`_dismissStartSec`, `DismissBlurSigma` (renderer property), `StartOpenAnimation(bool)`, `BeginDismiss()`/`FinalizeHide()`/`UpdateDismiss()`, constants `OpenScaleFrom`/`OpenScaleDur`/`OpenOpacityDur`/`DismissDur`/`DismissBlurSigma` — used consistently across Tasks 1–3. `Curve.EaseInOut` / `SpringEvaluator.Value` match the existing `Spotlight.Shell.Motion` API. ✓
