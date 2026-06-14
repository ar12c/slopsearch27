# Ask-AI feature — design spec

**Date:** 2026-06-14
**Branch:** `feat/native-rebuild`
**Status:** Approved design, pending spec review
**Scope:** Wire the Ask-AI engine into the native glass shell, with a liquid-split detaching answer card, the new-Siri row reveal, a settings panel, live model selection, the Alt+Space lifecycle, and metaball-merge glass lighting.

---

## 1. Goal and context

`Spotlight.Core` already ships a complete, unit-tested OpenAI-compatible Ask-AI engine (`AiClient` SSE streaming, `SseParser`, `QueryRouter`, `SettingsValidator`, `SettingsModel`). `Spotlight.Shell` already renders a live-refracting "liquid glass" pill via WGC capture + a custom HLSL refraction shader, plus a foreground overlay that draws a placeholder "Search or Ask" string, a prismatic caret, and a mic glyph.

What does **not** exist yet: any text input, any streamed-answer rendering, the summon/dismiss lifecycle, settings persistence, model selection, or the pill→answer motion. The pill is purely a visual surface today and the app auto-closes after 60 s.

This feature delivers a working Ask-AI flow: summon with **Alt+Space**, type a query, press Enter, watch the answer bloom out of the pill into a detached liquid-glass card and stream in row by row.

### Locked decisions (from brainstorming)
- **Answer surface:** a detached, rounded glass card below the pill.
- **Detach motion:** the **springy** liquid-split — a metaball droplet detaches from the pill's belly, the bridge stretches and *snaps*, the card settles below with a small gap; reverse on dismiss.
- **Merge technique:** a **true metaball merge** done analytically as a smooth-union (`smin`) of two SDFs in the refraction shader, so the pill, bridge, and card are **one continuous glass body**. The liquid-glass lighting (refraction, rim bead, specular, tint) flows across the whole merged body, bridge included.
- **Text reveal:** answer renders **top to bottom**, one row at a time as tokens arrive; each row does a **soft rise + subtle rebound + blur→sharp** entrance.
- **System prompt:** the `text_display_direct` variant from `system_prompt.json`, sent verbatim as the `system` message.
- **Model selection:** fetched **live from `/v1/models`**, chosen in the settings panel.
- **Settings entry:** a **gear button** in the pill opens a glass settings panel for Base URL, API Key, and Model. API key is DPAPI-encrypted at rest.
- **Lifecycle:** Alt+Space summons; Esc / focus-loss **hides** (does not close); no 60 s auto-close.

### Non-goals (deferred)
- App search / launching (the `QueryRouter` seam stays reserved).
- IME / CJK composition input (Latin typing + clipboard paste only in v1).
- Rich answer content beyond text + citation chips (no inline images, tables, or "app-native UI" despite the Siri prompt asking for them).
- Conversation history / multi-turn (each query is a fresh single-turn request).
- Voice / mic input (the mic glyph stays decorative).

---

## 2. Architecture

One always-on-top, layered, per-pixel-transparent Win32 window (the existing `CompositorHost` window), sized tall enough to contain the fully-open answer card. The pill sits top-center; the card region occupies the space below it. Everything is drawn into the single refraction swapchain that already exists; the WGC backdrop crop is widened to cover the whole window.

```
Spotlight.Core  (net8.0, pure logic — minimal additions)
  Ai/IAiClient        + ListModelsAsync(endpoint, ct)
  Ai/AiClient         system message injection; /v1/models GET + parse
  Ai/AiEndpoint       + SystemPrompt (string?)
  Settings/SettingsModel  (unchanged shape; see §7)

Spotlight.Shell  (net8.0-windows, all new UI/runtime work)
  App/SpotlightViewModel   state machine, debounce, wiring
  App/HotkeyService        Alt+Space global hotkey
  App/SettingsService      load/save settings.json, DPAPI key crypto
  App/SystemPromptProvider loads bundled text_display_direct prompt
  Input/TextInputField     editable text buffer + caret (query & settings fields)
  Render/GlassRenderer     (extended) drives merged-body cbuffer + spring
  Render/RefractionShader  (extended) smin SDF union + lighting across body
  Render/ForegroundOverlay (extended) query text, answer rows, chips, gear
  Render/AnswerView        row model + per-row reveal animation state
  Render/SettingsPanel     field layout over the card body
  Motion/Spring            spring/keyframe evaluator for split + reveal
```

Each unit has one purpose and a narrow interface; the GPU material, the input buffer, the state machine, and the persistence layer can each be understood and changed in isolation.

---

## 3. The merged glass body (rendering)

This is the core of the visual. Today `RefractionShader.Hlsl` evaluates a single rounded-rect SDF and, from it, derives coverage (alpha), a surface normal (SDF gradient), edge displacement + magnification of the blurred backdrop, chromatic dispersion, specular, sheen, and tint.

### 3.1 Two superellipse SDFs, smooth-unioned
Replace the single rounded-rect SDF with the smooth union of two **superellipse** (squircle) SDFs — one for the pill, one for the card:

```hlsl
// superellipse / squircle SDF: half-extents b, corner exponent n (~5), radius r
float sdSquircle(float2 p, float2 b, float r, float n) {
    float2 q = abs(p) - (b - r);
    float2 qp = max(q, 0.0);
    float outside = pow(pow(qp.x, n) + pow(qp.y, n), 1.0/n) - r;
    float inside  = min(max(q.x, q.y), 0.0);
    return outside + inside;
}

// polynomial smooth-min: k controls the blend (bridge) radius
float smin(float a, float b, float k) {
    float h = saturate(0.5 + 0.5*(b - a)/k);
    return lerp(b, a, h) - k*h*(1.0 - h);
}

float sdBody(float2 p) {
    float dPill = sdSquircle(p - cPill, bPill, rPill, nCorner);
    float dCard = sdSquircle(p - cCard, bCard, rCard, nCorner);
    return smin(dPill, dCard, kBlend);
}
```

The bridge — including its concave surface-tension fillets where it meets each blob — emerges from `smin` with no offscreen pass. Superellipse corners satisfy the open "Apple feel" item (continuous curvature, not circular arcs).

### 3.2 Lighting flows across the whole body
All downstream material is computed from `sdBody` and **its gradient**, so it applies uniformly to pill, bridge, and card:
- **Normal** = `normalize(∇ sdBody)` via a 4-tap finite difference. The neck's curvature produces correct normals along the bridge.
- **Refraction** = sample the blurred backdrop displaced along the normal, strongest in the bevel ring (near the edge), near-1:1 in the interior — so the bridge lenses the background like the rest of the glass.
- **Rim / Fresnel bead** = a bright bead ramped by distance-to-edge and `dot(normal, lightDir)`, running continuously around the merged silhouette (so the bridge has a rim).
- **Specular + sheen, tint, inner edge highlight, inner shadow** = all keyed off the same SDF/normal, so they read as one liquid body.

### 3.3 cbuffer additions (all live-tunable, host-driven per frame)
```
cPill, bPill, rPill      // pill center, half-extents, corner radius (physical px)
cCard, bCard, rCard      // card center, half-extents, corner radius
nCorner                  // superellipse exponent (~5)
kBlend                   // smooth-union blend radius — ANIMATED (see §4)
cardOpen                 // 0..1 open progress (gates content fade)
+ existing: RimWidth, DispStrength, ChromaSpread, SpecStrength, Sheen, LightDir, tint
```

### 3.4 Animated `kBlend` is mandatory
A constant `kBlend` looks gummy/elastic. The bridge must neck and snap: hold a **large** `kBlend` while fused, then **shrink `kBlend` toward 0** as the card separates, so the neck thins and pinches off crisply. `kBlend`, `cCard.y`, and `bCard.y` are all driven by the springy timeline in §4. This is the single most important tuning lever for "reads as Apple."

### 3.5 Honest fidelity bounds
This is a 2-D silhouette merge, not a fluid simulation: no stray secondary droplets, no true 3-D volume. With animated `kBlend` + superellipse corners it matches the *family* of motion and the continuous-material property of Apple's Liquid Glass split. Final feel requires screenshot iteration with the user — the implementer cannot self-judge "feel." Material realism (refraction quality / vibrancy) is a **separate** ongoing axis tracked by the earlier "Apple rim feel" spec; this spec does not claim to close it.

---

## 4. Motion

A small `Spring` evaluator (critically-damped spring or cubic-bezier keyframes; Composition `CreateScalarKeyFrameAnimation` is available) produces normalized progress that the host maps onto cbuffer fields each frame.

- **Summon:** pill scale 0.96→1.0 (subtle spring).
- **Open (springy split):** on first token (or on settings open), `cCard.y` slides down and `bCard.y` grows from a droplet to the full card; `kBlend` starts large (fused), then shrinks so the bridge stretches and **snaps**; a small overshoot on settle; `cardOpen` 0→1 gates content. Timing ≈ the explored "springy" curve (`cubic-bezier(.34,1.4,.5,1)`-ish, ~360–440 ms).
- **Dismiss / collapse:** reverse — card shrinks back toward the pill belly, `kBlend` grows to re-fuse, then the window hides (~220 ms).
- **Row reveal (per answer row):** on row commit, animate `opacity 0→1`, `translateY 11px→ -2px → 0` (subtle rebound), `blur 8px→0`, over ~260 ms, staggered top-to-bottom as rows arrive. Implemented as per-row animation state in `AnswerView`, applied when `ForegroundOverlay` draws each row (DirectWrite; blur via a cheap per-row blur or layer opacity+offset approximation).

---

## 5. Text input

No input infrastructure exists, so `TextInputField` owns it:
- Captures `WM_KEYDOWN` / `WM_CHAR` while the window has focus; maintains an editable UTF-16 buffer + caret index.
- Supports: printable chars, Backspace, Delete, Left/Right/Home/End, Ctrl+A (select-all), Ctrl+C/Ctrl+V via the Win32 clipboard.
- Rendered by `ForegroundOverlay` with DirectWrite; the existing prismatic caret blinks at the caret index; placeholder "Search or Ask" shows only when empty.
- The same control class is reused for the settings fields (Base URL, API Key — the key field renders masked dots).
- **Known limitation:** no IME composition window handling, so CJK/complex-script composition is out of scope for v1 (documented; Latin + paste works).

---

## 6. Data flow and state machine

`SpotlightViewModel` states: **Idle → Streaming → Answered → Error** (plus **Settings** as a parallel mode).

```
Alt+Space ─ summon ─▶ Idle (pill, focused, empty)
type ─▶ buffer updates; ~250 ms debounce is cosmetic only (no live calls)
Enter ─▶ QueryRouter.Route(query)
        └─ AskAi ─▶ build AiEndpoint{BaseUrl, Model, ApiKey, SystemPrompt=text_display_direct}
                   ─▶ IAiClient.StreamAsync(query, endpoint, ct)
        Open (springy split) begins as the first Token arrives:
          Token    ─▶ append text to current row; newline/blank-line starts a new row (row reveal fires)
          Citation ─▶ append a numbered chip row
          Done     ─▶ Answered
          Error    ─▶ Error (red-tinted error row)
Esc / focus-loss ─▶ cancel ct, collapse, hide
gear click ─▶ Settings mode (card body shows fields)
```

Streaming runs on a background task; UI updates marshal back to the dispatcher/render thread. A new query or dismiss cancels the in-flight `CancellationToken`.

---

## 7. Settings, persistence, model selection

- **`SettingsService`** reads/writes `%AppData%\LiquidSpotlight\settings.json`. Shape mirrors `SettingsModel` (`BaseUrl`, `Model`, `ApiKey`, `Hotkey`) plus a cached `Models` list (string[]). On first run it writes a template with defaults (`https://api.openai.com/v1`, `Alt+Space`) and no key.
- **API key at rest:** encrypted with DPAPI (`CryptProtectData` / `CryptUnprotectData`, CurrentUser scope) via P/Invoke; stored base64 in the JSON; held in plaintext only in memory; never logged. `SettingsValidator` (exists) validates on save.
- **Settings panel** (gear button, top-right of the pill): blooms open using the **same** detached card body + metaball motion as the answer card, but renders fields instead of rows — Base URL, API Key (masked), Model (dropdown). Reuses `TextInputField`.
- **Model list:** `AiClient.ListModelsAsync` does `GET {BaseUrl}/models` with the bearer key, parses the OpenAI `{ data: [ { id } ] }` shape, returns ids. Fetched when the settings panel opens (and cached to `settings.json`). The dropdown lists them; the chosen id becomes `SettingsModel.Model`. On fetch failure, fall back to the cached/saved model and show an inline notice.

---

## 8. Lifecycle and hotkey

- **`HotkeyService`** registers **Alt+Space** with `RegisterHotKey`; `WM_HOTKEY` in the existing message loop toggles summon/hide. Hotkey string comes from settings (`SettingsValidator` already requires it non-empty).
- **Remove** the 60 s `autoCloseMs` timer (`Program.cs` / `CompositorHost`); the window persists.
- **Hide, don't close:** Esc and focus-loss (`WM_KILLFOCUS` / `WM_ACTIVATE`) collapse the card and `ShowWindow(SW_HIDE)`; WGC capture pauses while hidden (battery); re-summon is instant (`SW_SHOW` + focus). 
- **Tray icon** with a Quit item for real exit (`Shell_NotifyIcon`).

---

## 9. Core additions (with tests)

- `AiEndpoint` gains `string? SystemPrompt`. When set, `AiClient.StreamAsync` prepends `{ role:"system", content: SystemPrompt }` before the user message. **Test:** request body includes the system message in order when set, and omits it when null.
- `IAiClient.ListModelsAsync(AiEndpoint, CancellationToken)` → `IReadOnlyList<string>`. Consistent with the client's no-throw contract, it returns an **empty list on any failure** (HTTP error, network error, malformed JSON); the Shell shows the inline notice and falls back to the saved model. **Tests:** parses a `/models` fixture; returns empty on HTTP error and on malformed JSON.
- `SystemPromptProvider` (Shell) loads the `text_display_direct` value from a bundled `system_prompt.json` copied to output; **test** (Shell-side or a small Core helper) that the variant key resolves and is non-empty.

Shell rendering/motion/input is verified by building the exe and handing it to the user for screenshots, per the established HANDOFF workflow — not by automated UI tests.

---

## 10. Error handling

| Condition | Behavior |
|---|---|
| No API key / invalid Base URL on Enter | Inline row: "Add your API key in settings" + auto-open settings |
| Stream `Error` event | Red-tinted error row with the message; state → Error; pill stays usable |
| `/v1/models` fetch fails | Keep cached/saved model; inline notice in settings |
| DPAPI decrypt fails (e.g. copied profile) | Treat key as missing; prompt re-entry |
| Hotkey registration fails (taken) | Log; tray menu still summons; notice on next open |

---

## 11. Build / run / verify

- Build: `dotnet build LiquidSpotlight.sln` (existing `run.ps1` builds + launches).
- `Spotlight.Core.Tests` must stay green (21 tests + the new Core tests).
- Manual verify loop: launch → Alt+Space summons → type → Enter → springy split + streamed rows → Esc hides → re-summon → gear → settings → model dropdown populates from `/v1/models`. Hand the exe to the user for screenshots at each visual milestone (split feel, row reveal, glass lighting across the bridge) and tune against them.

---

## 12. Implementation order (single plan, built in sequence)

1. **Lifecycle first** — `HotkeyService` (Alt+Space), remove 60 s auto-close, hide-not-close + tray. (Makes the app usable to iterate on.)
2. **Text input** — `TextInputField` + DirectWrite query rendering in `ForegroundOverlay`.
3. **Wire streaming** — `SpotlightViewModel` state machine; `AiEndpoint.SystemPrompt`; route Enter → `StreamAsync` → rows (plain, no animation yet).
4. **Merged glass body** — extend `RefractionShader` (smin of two superellipse SDFs) + `GlassRenderer` cbuffer; static open card with lighting across the bridge.
5. **Motion** — `Spring`; springy split with animated `kBlend` neck/snap; collapse on dismiss.
6. **Row reveal** — per-row soft-rise + subtle-rebound + blur→sharp, top-to-bottom.
7. **Settings + live models** — `SettingsService` (DPAPI), gear button, settings panel over the card body, `ListModelsAsync` dropdown.

Each step ends with a build + a screenshot hand-off for the visual steps.

---

## 13. Revision (2026-06-14b) — validated via web demo

A browser flow demo (`web-demo/spotlight-demo.html`) was built to judge motion/feel before touching the
shader. The user approved the flow below. **It revises the locked "springy metaball liquid-split" (§4 / step 5).**

### 13.1 Activation model (replaces the §6 "Enter → split" framing)
The Apple Spotlight/Siri model: typing searches **apps** (app search deferred — reserved `QueryRouter`
seam), and **when no app matches, the query defaults to Ask AI**. Until app search exists, every Enter
routes to AI. No new gesture or hotkey — the activation *is* the no-match fallback.

### 13.2 Shape + material
- **Search bar = full capsule** — corner radius = height/2 (fully rounded side ends).
- **Answer panel = fully-rounded** soft corners (~46 px), not a tall rounded-rect with sharp-ish corners.
- **Reverse-exponential gradient** — the black-top→glass-bottom alpha holds rich near the top, then decays
  along a convex (exponential) curve to a faint glass foot. Not a linear ramp.

### 13.3 Motion (replaces the metaball split — NO smin neck/bridge)
The pill and answer are **separate clean panels** connected by a **scale-up morph**, not a fluid merge:
1. **Enter →** a small **"Looking into it…" pill** (spinner + label) appears below the search bar and
   **scales up** (`scale .55 → 1`, spring) — a pop entrance, not a height unroll.
2. After a short beat (~600 ms), that pill **morphs into the answer panel**: it widens to full width, its
   corners soften, and the "Looking into it" label crossfades out.
3. The answer panel's **height grows smoothly downward** as rows arrive (animated/transitioned height —
   explicitly NOT a choppy step). Scaling/expansion is downward (origin = top center).
4. **Row reveal** unchanged in spirit (§4): rise + subtle rebound + blur→sharp, quick top-to-bottom stagger.
5. **Fast timings throughout** — the demo runs ≈0.24–0.36 s per transition; tune against the demo, not the
   older ~360–440 ms figures in §4.

### 13.4 Native mapping (supersedes steps 4–6)
- **Shader:** drop the `smin` *blend* — render the pill and card squircles with `kBlend ≈ 0` (plain `min`,
  two disjoint clean bodies) so there are **no side-notch artifacts**. The merged-body code from step 4 stays
  but the neck is disabled.
- **Motion:** the "morph" maps to animating the **card squircle's half-extents (`bCard`) + corner radius +
  a whole-card scale**, plus the looking-label crossfade — driven by the `Spring` evaluator (still step 5).
  No animated `kBlend` neck/snap.
- **State machine:** add an explicit **`Looking`** state (Enter → Looking → first token → Answered),
  surfaced as the scaling "Looking into it…" pill.
- `web-demo/spotlight-demo.html` is the **visual reference of record** for steps 5–6.
