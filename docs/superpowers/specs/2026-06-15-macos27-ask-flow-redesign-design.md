# macOS 27 "Ask" Flow Redesign — Design Spec

**Date:** 2026-06-15
**Status:** Approved visuals (via brainstorming visual companion); pending spec review
**Branch:** `feat/native-rebuild`

## 1. Goal

Recreate the macOS 27 Apple‑Intelligence "Ask" experience for our existing Ask‑AI flow, **layered onto the existing liquid‑glass material** (refraction shader + composited glass surface). We keep the glass identity and the existing state machine; we replace the loading indicator, restructure the answer panel to match the macOS 27 layout, and add panel chrome — all rendered through the same glass.

Reference: three macOS 27 screenshots — a "Working" loading pill, a "Looking into it" loading pill, and an expanded answer panel with close/expand chrome, a question title, a Markdown answer, and a bottom "Ask" follow‑up bar.

## 2. Scope

**In scope**
- New **6‑orb loading animation** replacing the current arc spinner.
- **"Working" / "Looking into it"** label treatment on the loading pill.
- **Answered‑state panel layout**: close (✕) + expand (↗) chrome, question‑as‑title, Markdown body (scrollable), bottom **"Ask"** follow‑up bar.
- **Liquid‑glass chrome buttons** (close, expand) — refractive glass with bright rim, **no** dark/black gradient fill.
- **Expand toggle** → a larger floating panel (toggle to restore).
- Confirm/retain the **black‑top → transparent‑bottom** pill gradient (matches current implementation).

**Out of scope (unchanged)**
- The refraction shader itself, capture pipeline, open/dismiss whole‑overlay animation (`OpenScale`/`DismissBlurSigma`), settings panel, query routing, AI streaming, Markdown parser, DPAPI settings.
- The web demo is a reference playground only; it is not the shipping surface.

## 3. Settled visual design

### 3.1 Loading orb cluster (replaces the arc spinner)
- **6 orbs** arranged at hexagon points = **3 opposite pairs** sharing 3 axes (0°, 60°, 120°).
- **True position swap:** for each pair, the **lead** orb moves first — brightening and growing (≈1.8×) — crossing through the cluster center to the opposite slot; the **partner** orb follows a beat later into the vacated slot. They hold swapped, then swap back. The three pairs take turns (staggered ~⅓ cycle) so there is always one bright orb leading a swap.
- **Whole cluster slowly rotates** underneath the swaps.
- **Timing (settled):** swap cycle ≈ **12 s** (long, calm); cluster rotation ≈ **9 s** per revolution; lead/partner offset ≈ 0.5 s; pair stagger ≈ 4 s.
- **Orb look:** white core with soft bluish glow (resting: small + dim ~0.45 opacity; active: large + full opacity + stronger glow). Sizes scale off pill height (resting diameter ≈ 8px at h≈60; active ≈ 1.8×).
- Replaces the current `_spinnerTrackBrush`/`_spinnerArcBrush` ring + 514°/s arc.

### 3.2 Loading pill material
- Existing liquid glass with the **black gradient** that matches the current implementation: **opaque‑black at the top → transparent at the bottom** (`linear-gradient(180deg, black .88 → transparent)`), so the refraction shows through the clear lower half.
- Strong top inner highlight + 1px rim, as today.

### 3.3 Answered‑state panel
- Rounded glass card (existing morph target), corner radius as today (~46px equiv).
- **Top chrome row:** ✕ close (top‑left), ↗ expand (top‑right).
- **Question as title:** the submitted query rendered as a bold white title line at the top of the body.
- **Body:** existing Markdown rows (paragraphs, bold inline, bullet list with bold lead‑ins + glowing dot markers, headings, citations). Scrolls when taller than the panel.
- **Bottom "Ask" bar:** the follow‑up input, anchored to the **bottom** of the panel, placeholder **"Ask"**, with a compose glyph (left) and mic affordance (right).

### 3.4 Glass chrome buttons (close, expand)
- Circular, **pure liquid glass**: refract what is behind them, bright top sheen + 1px rim, **no black gradient fill**.
- Diameter ~32px; glyphs ✕ and ↗ in near‑white with a soft shadow for legibility over bright refraction.

## 4. Architecture — where this lands

Existing seams (confirmed in code) we build on:

| Concern | Existing seam |
|---|---|
| UI state machine | `SpotlightViewModel.SpotlightState` = `Idle / Looking / Streaming / Answered / Error / Settings` |
| Looking content draw | `ForegroundOverlay.DrawLookingContent(ctx, centerX, centerY, lookAlpha, spinnerAngleDeg, pillHeight)` |
| Looking→answer crossfade | `GlassRenderer.LookToAnswer`, `GlassRenderer.InLookingPhase` |
| Answer rows draw | `ForegroundOverlay.DrawAnswerRows(...)`, classified by `MarkdownParser` |
| Query/follow‑up input | `TextInputField` + `ForegroundOverlay.Draw(...)`; `PlaceholderText = "Search or Ask"` |
| Card geometry per state | host `CompositorHost` → `GlassRenderer.SetBodyGeometry(...)`, eased springs (`MorphDur`, `TrackHeightDur`, spring = cubic‑bezier(.32,1.35,.5,1)) |
| Button pattern + hit‑test | gear button: `_gearRect` set in `Draw`, exposed via `GearRect`/`GearRectPx`, hit‑tested in host with `PointInRect(cx,cy,GearRect)` |
| Animation clock | `_spinClock` (Stopwatch) in `GlassRenderer`; host `_animClock` for morph/dismiss |
| Open / dismiss | `GlassRenderer.OpenScale`, `DismissBlurSigma`; host `BeginDismiss()` |

The orb loader, the chrome buttons, and the bottom Ask bar are all drawn by `ForegroundOverlay` (D2D/DirectWrite) over the finished glass, exactly like the existing spinner and gear button. No new render surface is introduced.

## 5. Components

### 5.1 Orb loader — `DrawLookingContent` rewrite
- Keep the method signature and call site (host already calls it inside `InLookingPhase && LookToAnswer < 1f`, fed by `_spinClock`). Replace the body: instead of one rotating arc, compute 6 orb positions and draw filled, glowing ellipses.
- Drive phase from a continuous seconds value (the existing Stopwatch); pass elapsed seconds rather than a single `spinnerAngleDeg` (extend the signature or add an overload). All motion is deterministic from elapsed time → no per‑frame allocation, resumes cleanly.
- Per‑orb position = axis rotation (0/60/120 + cluster spin) combined with a per‑pair lead/partner `translate` along the axis (center‑crossing swap). Brightness/scale envelope keyed to the same per‑orb phase.
- Glow = layered ellipses (wide faint + tight bright) or a radial gradient brush; opacity multiplied by `lookAlpha` so it crossfades out as the card morphs in (preserves existing behavior).

### 5.2 "Working" / "Looking into it" label
- The label string becomes **stateful**: show **"Looking into it"** on first entry to `Looking`; switch to **"Working"** after a short dwell (e.g., ~1.2 s) or when the request has been dispatched. Single source of truth in the view model or host; passed into `DrawLookingContent`.
- Crossfades out with the orbs as `LookToAnswer → 1`.

### 5.3 Answered‑state panel layout
- Today the query pill is **top‑anchored** and the card grows below. In the answered state we render the macOS 27 arrangement inside the card:
  1. **chrome row** (close/expand) pinned top,
  2. **title** = submitted query (bold), 
  3. **answer body** (existing `DrawAnswerRows`) in a scrollable region,
  4. **Ask bar** pinned to the card bottom.
- The follow‑up input reuses `TextInputField`; in answered state its glyph row renders at the card bottom with placeholder **"Ask"** (the `PlaceholderText` constant becomes context‑dependent: "Search or Ask" when idle, "Ask" in the answered panel).
- Submitting in the Ask bar starts a new query (existing `Submit` path), morphing back through Looking → answer.

### 5.4 Glass chrome buttons
- Draw two circular glass buttons in `ForegroundOverlay` during the answered/streaming card draw. Mirror the gear‑button mechanics:
  - expose `CloseButtonRect` and `ExpandButtonRect` (TARGET px), set during draw, surfaced on `GlassRenderer` like `GearRectPx`.
  - host hit‑tests them in `WM_LBUTTONUP`/HitTest exactly like the gear (`PointInRect`).
- Visual: no dark fill; rely on the glass beneath + a bright rim + top sheen highlight + glyph. (The shader already produces refraction for the card region; the buttons are drawn as bright‑rim circles with a subtle inner highlight rather than a separate refraction pass.)
- **Close (✕):** triggers the existing `BeginDismiss()` (whole‑overlay blur+fade) → back to hidden/Idle.
- **Expand (↗):** toggles expanded state (see 5.5).

### 5.5 Expand → bigger floating panel
- Add an `_expanded` bool (host) toggled by the expand button.
- When expanded, the card target half‑extents grow (wider + taller, clamped to a margin inside the monitor work area); when restored, they return to the content‑driven size. The change is animated by the **existing card springs** (`MorphDur` / `TrackHeightDur`), so expand/restore reuses the morph machinery — no new animation system.
- The expand glyph reflects state (↗ when collapsed, ↙/⤡ when expanded). Still a centered floating overlay (not OS‑fullscreen).
- Re‑summon / new query resets `_expanded = false`.

### 5.6 Pill black gradient
- Confirm the loading pill and answered panel keep the **black‑top → transparent‑bottom** gradient (current implementation). No change expected beyond verifying it reads correctly behind the new orb loader.

## 6. State & data flow
- View model remains the single writer of state/rows on the message thread (unchanged threading contract). New UI‑only state: the loading **label phase** and the host **`_expanded`** flag — both message‑thread only.
- Render path each frame: host computes card geometry per `SpotlightState` → `SetBodyGeometry` → `GlassRenderer.RenderFrame` → `ForegroundOverlay` draws orbs (Looking), or chrome + title + rows + Ask bar (Answered/Streaming/Error).

## 7. Animation timing (settled)
| Element | Value |
|---|---|
| Orb swap cycle | ~12 s |
| Orb cluster rotation | ~9 s / rev |
| Lead→partner offset | ~0.5 s |
| Pair stagger | ~4 s (⅓ cycle) |
| Orb active scale | ~1.8× resting |
| Label dwell (Looking→Working) | ~1.2 s |
| Card morph / expand | existing `MorphDur` 0.36 s, `TrackHeightDur` 0.32 s, spring cubic‑bezier(.32,1.35,.5,1) |
| Close (dismiss) | existing `DismissDur` 0.24 s, `DismissBlurSigma` 12 |

## 8. Error & edge handling
- **Error** state: keep current inline error rows in the panel; chrome (close/expand) still available; Ask bar still present to retry.
- **Missing key:** unchanged (inline message + open settings).
- **Expanded + new query:** reset to collapsed before morphing.
- **Crossfade safety:** orbs only draw while `InLookingPhase && LookToAnswer < 1f` (existing guard), so they never linger behind the answer.
- **Hit‑test rects** are only valid after a draw and only active in the relevant state (close/expand default‑empty when not in the answered/streaming card), mirroring `_gearRect = hasText ? default : gearRect`.

## 9. Testing
- **Unit (Spotlight.Core.Tests):** label‑phase logic (Looking→Working dwell) if placed in core; existing Markdown/AiClient tests unchanged.
- **Pure geometry helpers:** orb position/scale/brightness as functions of elapsed seconds — unit‑testable without a device (e.g., at t=0 all orbs at rest slots; lead orb past 50% of its window is on the far side; positions are continuous).
- **Manual (per memory `overlay-manual-verify`):** Alt+Space → submit a query → confirm orb swap + "Looking into it"→"Working" label → answer panel with title, body, glass close/expand, bottom Ask bar → expand toggles larger panel → close dismisses. Build the Shell csproj alone (memory `shell-dll-lock-build`).

## 10. Risks / notes
- **Bottom‑anchored Ask bar** is the biggest structural change (input currently top‑anchored). Must keep caret hit‑testing, wrap growth, and selection working in the new position — reuse the existing query layout code, only relocate its rect.
- **Glass buttons without a dedicated refraction pass** may read flatter than the mockup's CSS displacement. Acceptable: bright rim + sheen over the already‑refracted card is the target; revisit if it looks pasted‑on.
- Orb glow fill rate is trivial (6 small ellipses); no perf concern.

## 11. Open questions
- None blocking. Follow‑up bar label confirmed as **"Ask"**; expand confirmed as **bigger floating panel**; visual scope confirmed as **layer onto glass**.
