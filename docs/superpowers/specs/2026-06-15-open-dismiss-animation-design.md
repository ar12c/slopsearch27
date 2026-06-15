# Open / Dismiss Animation — Design

**Date:** 2026-06-15
**Branch:** feat/native-rebuild
**Status:** Approved (design); pending implementation plan

## Goal

Replace the instant show/hide of the Spotlight overlay with two animations:

- **Open** (every summon): the overlay scales `1.2 → 1.0` and fades opacity `0 → 1`.
- **Dismiss** (Esc / focus-loss / toggle-off): the overlay blurs out (gaussian) while
  opacity fades `1 → 0`. No scale change on dismiss.

## Current state

- `CompositorHost.Summon()` / `Hide()` are deliberately instant
  (`ShowWindow SW_SHOW/SW_HIDE`); comments flag animation as a later task.
- The whole overlay is a single **center-anchored `glass` `SpriteVisual`**
  (`AnchorPoint 0.5,0.5`, `RelativeOffsetAdjustment 0.5,0.5`) fed by a D2D/D3D11
  swapchain the app renders itself in `GlassRenderer.RenderFrame`.
- The shader pass writes the backbuffer **directly** (`RunShaderPass(_backbufferRtv)`),
  then the D2D overlay (text/caret/rows/settings) draws over it.
- An existing in-content morph system (`_animClock` + `SpringEvaluator`, `Curve.Spring`
  = `cubic-bezier(.32,1.35,.5,1)`) animates the answer card.
- **Win2D is unavailable** (csproj comment: binds to the WinUI compositor, not the
  system compositor) — so no free `CompositionEffectBrush` blur. The renderer already
  owns a D2D `GaussianBlur` in its backdrop effect graph.

## Architecture — layer split

Two animation systems already exist; each does what it is best at.

### Composition layer (compositor thread) — scale + opacity
KeyFrame animations on the existing `glass` visual (already center-anchored, so scale
pivots about the center):

- `Vector3KeyFrameAnimation` on `Scale`.
- `ScalarKeyFrameAnimation` on `Opacity`.

These run on the compositor thread, decoupled from the render loop, and need no
swapchain changes.

### Render pipeline (render tick) — gaussian blur
Only the pipeline can blur the full composite (glass + text + chrome). During dismiss
**only**, the shader + overlay render into an offscreen texture; a D2D `GaussianBlur`
(σ driven by the dismiss clock) then draws that texture into the backbuffer.

When **not** dismissing, the present path is unchanged (shader writes the backbuffer
directly) — zero overhead on the hot path.

## Animation parameters (tunable constants, beside `LookEntranceDur`/`MorphDur`)

| Phase   | Property | From → To        | Duration | Curve        |
|---------|----------|------------------|----------|--------------|
| Open    | Scale    | `1.2 → 1.0`      | `0.34s`  | Spring       |
| Open    | Opacity  | `0 → 1`          | `0.12s`  | EaseOut      |
| Dismiss | Opacity  | `1 → 0`          | `0.24s`  | EaseInOut    |
| Dismiss | Blur σ   | `0 → ~12`        | `0.24s`  | EaseInOut    |

Scale is held at `1.0` during dismiss (faithful to "blur + fade only"). All numbers are
starting points; the user calibrates from the running app.

## Control flow

### Summon (open)
1. `Summon()` runs its existing setup (state reset, capture resume, show/foreground/focus).
2. Set the `glass` visual's `Scale` to `1.2` and `Opacity` to `0`, then start the open
   KeyFrame animations toward `1.0` / `1.0`.
3. Clear any `Dismissing` state (re-summon mid-dismiss snaps back to open).

### Dismiss
1. The triggers that call `Hide()` today (Esc, `WM_ACTIVATE` WA_INACTIVE, toggle-off)
   instead call a new `BeginDismiss()`:
   - If already dismissing or not visible, no-op.
   - Cancel the in-flight Ask-AI stream (as `Hide()` does today).
   - Enter `Dismissing`: record the dismiss start time on the render clock; start the
     Composition opacity `1 → 0` animation; the render pipeline begins ramping blur σ.
   - Keep the window **visible** and **capture running** so frames keep presenting and
     the blur is live.
2. `RenderTick` keeps firing (swapchain keeps presenting → vsync waitable keeps signaling).
   Each tick computes dismiss progress `= elapsed / DismissDur` and the corresponding σ.
3. When `elapsed ≥ DismissDur`, **finalize**: `SW_HIDE`, `PauseCapture()`, clear answer
   selection / mouse gesture, reset the dismiss state, and run `ResetMorphState()` so the
   next summon is fresh. (`ResetMorphState` already resets the card morph machine.)

### Re-summon during dismiss
`Summon()` clears `Dismissing` and restarts the open animations from the current
(partly-faded) scale/opacity, so it animates back in without a pop.

## Components touched

- **`CompositorHost`**
  - Keep a reference to the `glass` `SpriteVisual` (currently local in `BuildVisualTree`).
  - `Summon()` → start open animations.
  - Replace direct `Hide()` calls from Esc / WA_INACTIVE / toggle with `BeginDismiss()`;
    keep a private `FinalizeHide()` with the old `SW_HIDE` + pause-capture body.
  - New dismiss state fields + dismiss clock; finalize check in `RenderTick`/
    `UpdateBodyGeometry`.
  - Helpers to build + start the Composition KeyFrame animations.
  - Feed the current dismiss σ (and a `dismissing` flag) to `GlassRenderer` each tick.
- **`GlassRenderer`**
  - New offscreen composite texture + RTV + D2D target, and a dedicated `GaussianBlur`
    effect for the dismiss pass (created lazily / at init alongside the existing ones).
  - `RenderFrame`: when dismissing, render shader+overlay into the offscreen target, then
    D2D-blur it into the backbuffer at the current σ; otherwise the existing direct path.
  - A setter for the dismiss σ / dismissing flag.
  - Dispose the new resources.

## Untouched

- The in-content answer-card morph: during dismiss it simply freezes under the
  whole-overlay blur+fade rather than running its own collapse. No metaball/morph changes.
- Settings panel, input, hit-testing, drag, AI streaming: unaffected.

## Testing / verification

- `SpringEvaluator` already has deterministic unit tests; the new timing constants reuse
  it, so no new pure-logic surface needs tests beyond what exists.
- The animations are GPU/Win32-bound and cannot be screenshotted (overlay is excluded
  from capture) — verified manually via Alt+Space summon/dismiss, per project convention.

## Risks / notes

- Blur of the composite bleeds the glass softly into the transparent margin near the
  edges during dismiss — desired (soft edges), and only visible mid-dismiss.
- The blur pass allocates one extra full-window texture; created once, reused. Negligible.
- Finalize is gated on the render-pipeline dismiss clock; the Composition opacity uses the
  same `DismissDur` constant so the two finish together.
