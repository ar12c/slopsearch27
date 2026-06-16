# Ask-AI Panel — Conversational Redesign (macOS Intelligence "Ask")

**Date:** 2026-06-16
**Status:** Approved via brainstorming (visual companion); pending spec review
**Branch:** `feat/native-rebuild`
**Supersedes (in part):** the chrome/expand decisions in `2026-06-15-macos27-ask-flow-redesign-design.md`

## 1. Goal

Make the Ask-AI answer panel read like the real macOS Apple-Intelligence "Ask" experience — a **conversation in glass**, not a titled card. The user compared the current build (bold left-aligned "Hello" title, chunky glass close/expand buttons, gear+mic Ask bar) against the genuine Apple panel (right-aligned question bubble, minimal chrome, flowing answer, "Ask Siri" bar with attach + mic) and found "the overall vibe and design is just off."

This is mostly **re-shaping and re-targeting existing seams** — the bottom Ask bar, close/expand chrome, content-measured loading label, morph springs, and a per-row blur→sharp reveal already exist. One genuinely new feature is added: **functional file attachments**.

Reference: two Apple "Ask" screenshots the user supplied — a compact loading pill ("Reading about…"), and an expanded answer panel with ✕/expand chrome, a right-aligned question bubble, a Markdown answer, and a bottom "Ask Siri" bar with a left affordance + mic.

## 2. Scope

**In scope**
1. **Question → right-aligned chat bubble** (replaces the bold left-aligned title).
2. **Chrome: remove expand, add gear.** Top row = ✕ close (left) + ⚙ settings (right). The expand-to-bigger-panel feature is removed entirely.
3. **Ask bar: gear → paperclip.** Left glyph becomes 📎 attach-files; mic stays (affordance only); placeholder "Ask".
4. **Loading pill hugs its content** — pill background width = measured (orbs + gap + label) + padding.
5. **Answer reveal tuning** — push the existing per-row reveal toward blur→sharp + larger upward rise + spring/rebound settle; **answer rows only** (question bubble excluded).
6. **One consistent transition language** — summon, pill→card morph, and dismiss share the existing spring; one card throughout; settings is the only separate surface.
7. **NEW: functional file attachments** — `IFileOpenDialog` picker, attachment chips above the Ask bar, and multimodal send through `AiClient` (images as base64 `image_url` parts, text files inline as `text` parts).

**Out of scope / unchanged**
- The refraction shader, capture pipeline, open/dismiss overlay machinery (reused, not rewritten), query routing, Markdown parser, DPAPI settings storage, SSE streaming/citation parsing.
- **Expand-to-bigger-panel** — deliberately removed, not deferred.
- **Mic** — affordance only; no speech-to-text.
- **Vision-capability gating** — not added; the user's configured model governs whether image parts are honored.

## 3. Settled visual design

### 3.1 Question chat bubble
- Right-aligned rounded-rect glass bubble at the top of the card body (below the chrome row), max width ~78% of the body, subtle white-tint fill + 1px rim, trailing text alignment, white text.
- **Not** animated by the answer reveal — appears immediately when the card morphs in.

### 3.2 Chrome row
- **✕ close** (top-left) → existing `BeginDismiss()`.
- **⚙ gear** (top-right, replacing ↗ expand) → opens the existing settings panel (`_settingsOpen` mode).
- Both keep the current glass-button visual (bright rim + sheen, no dark fill).

### 3.3 Ask bar
- Bottom-anchored (already implemented). Left glyph **📎 paperclip** (attach), placeholder **"Ask"**, right glyph **🎤 mic** (inert).
- When ≥1 file is attached, a **chip row** renders directly above the Ask bar: each chip shows an icon + filename + a small ✕ to remove it.

### 3.4 Loading pill
- The glass pill **wraps its content exactly**: width = orb-cluster width + gap + measured label width + symmetric horizontal padding; height unchanged. Re-fits when "Looking into it…" → "Working…".
- Orb cluster + label unchanged otherwise.

### 3.5 Answer reveal (answer rows only)
- Each answer row enters: **blur → sharp**, **rises up from below**, with a **slight overshoot/rebound** before settling. Lines staggered.
- The question bubble, chrome, chip row, and Ask bar do **not** use this reveal.

## 4. Architecture — where this lands (confirmed seams)

### 4.1 Shell (`Spotlight.Shell`)

| Concern | Seam | Change |
|---|---|---|
| Question title (left, bold) | `ForegroundOverlay.cs:1640` `DrawCardTitle`; `_titleFormat` at `:608` | Replace with right-aligned bubble draw (rounded-rect fill + trailing text). |
| Answer rows + reveal | `ForegroundOverlay.cs:1036` `DrawAnswerRows`; reveal logic `:1157`; constants `:319-331` | Tune `RevealRiseFrom`, `RevealDuration`, blur fraction, add spring overshoot. Answer-only (already scoped to rows). |
| Chrome buttons | `ForegroundOverlay.cs:1662` `DrawCardChrome`; rects `_closeRect`/`_expandRect` `:1673-1674`; glyphs `:1696-1717` | Keep close; repurpose the right button as **gear** (settings glyph), drop ↗/↙ expand glyphs. |
| Chrome hit-test | `CompositorHost.cs:1404-1414` (`CloseRectPx`, `ExpandRectPx`) | Close → dismiss (unchanged). Right button → open settings instead of toggling expand. Rename `Expand*` → `Settings*` (or repurpose) on `GlassRenderer` (`:250-253`). |
| Loading pill draw | `ForegroundOverlay.cs:1523` `DrawLookingContent`; label measure `:1540-1546` | No change to draw; pill **width** is set by host geometry (below). |
| Looking-state geometry | `CompositorHost.cs` Looking-phase card sizing → `GlassRenderer.SetBodyGeometry` (`:342`) | Set Looking width = measured content width + padding so the glass hugs the pill. Expose a measured-content-width path from the overlay (mirror the existing label-measure). |
| Morph / springs | `CompositorHost.cs:161-167` (`MorphDur` etc.); `Spring.cs:79-80` `cubic-bezier(.32,1.35,.5,1)`; `OpenScale` `GlassRenderer.cs:222`; `DismissBlurSigma` `:213` | Reuse as-is; align timings for one continuous feel. |
| Ask bar | `GlassRenderer.cs:1021-1073` (layout + Draw); gear glyph `ForegroundOverlay.cs:81/899-907`; mic `:78/920-925`; `GearRectPx` `GlassRenderer.cs:248` | Replace gear glyph/rect with **paperclip** (attach). Mic unchanged. Gear leaves the Ask bar entirely. |
| Expand state | `CompositorHost.cs:146/434/1067-1095/1132/1412`; `GlassRenderer.Expanded` `:256/1107`; `ForegroundOverlay.cs:1663` | **Remove** `_expanded`, expanded-geometry block, toggle, re-morph edge-detect, and the `Expanded` plumbing. |
| File picker | `Win32.cs` (no file-dialog interop today) | **Add** `IFileOpenDialog` COM interop (CoCreateInstance + interface), multi-select, invoked off the message thread; returns selected paths. |

### 4.2 Core (`Spotlight.Core`)

| Concern | Seam | Change |
|---|---|---|
| Request body | `AiClient.cs:57-68` — `messages.Add(new { role="user", content = query })` | When attachments present, build `content` as a **parts array** (`{type:"text",text}` + `{type:"image_url",image_url:{url:dataUrl}}` for images, `{type:"text",text:fileText}` for text files). Text-only keeps the **string** shape (backward-compatible). |
| `StreamAsync` signature | `IAiClient.cs:17`; `AiClient.cs:46` | Add an optional attachments parameter, e.g. `IReadOnlyList<AiAttachment> attachments = default`. `AiAttachment` = new Core model (kind, mimeType, bytes/text, fileName). |
| Tests | `AiClientTests.cs:76`, `AiClientExtensionsTests.cs:79/81` assert string `content` | Keep passing for text-only (string preserved). Add new tests asserting parts-array shape when attachments present and ordering (system → user). |

## 5. Components

### 5.1 `AiAttachment` (Core, new)
- Pure model: `Kind` (Image | TextFile), `FileName`, `MimeType`, and payload (`byte[]` for images, `string` for text). No I/O — the Shell reads the file and constructs this.
- Pure helper to render an attachment into its OpenAI content part(s); unit-testable without a device or network.

### 5.2 Attachment state (Shell, view model)
- `SpotlightViewModel` gains a message-thread-only list of pending attachments. Add/remove on the message thread; passed into `Submit` → `StreamAsync`.
- On `Reset()` (re-summon) and after a successful submit, the pending list is cleared per the "one card / fresh each summon" rule.
- File reading (and image→base64) happens when the file is picked, off the message thread; the resulting `AiAttachment` is handed back to the message thread.

### 5.3 Paperclip + chips (Shell, overlay)
- Paperclip replaces the gear glyph/rect in the Ask bar; click opens the `IFileOpenDialog`.
- Chip row drawn above the Ask bar in Answered/Streaming/Idle-with-attachments states; each chip exposes a remove-✕ hit rect (mirror the existing gear/close rect pattern).

### 5.4 Settings gear in chrome
- The right chrome button opens settings via the existing path the Ask-bar gear used. The Ask-bar gear's open-settings wiring moves to the chrome button; everything else about the settings panel is unchanged.

## 6. State & data flow
- View model remains the single message-thread writer of state/rows (threading contract unchanged). New message-thread-only state: the pending-attachments list. Removed state: host `_expanded` / `_lastExpanded`.
- Submit path: message thread builds `AiAttachment[]` (already materialized at pick time) → `AiClient.StreamAsync(query, endpoint, attachments, ct)` → background enqueues events → `Drain` applies (unchanged).

## 7. Animation timing
- Reuse existing constants (`MorphDur 0.36`, `MorphRadiusDur 0.32`, `TrackHeightDur 0.32`, `CollapseDur 0.22`, spring `cubic-bezier(.32,1.35,.5,1)`, `OpenScale`, `DismissBlurSigma`).
- Reveal target (tune from current `:319-331`): larger rise (~14–18px), longer duration (~0.5–0.62s), blur active over a larger early fraction, spring curve with overshoot, stagger ~0.10–0.12s/row. Final values dialed against screenshots with the user.

## 8. Error & edge handling
- **Error state:** inline error rows unchanged; chrome (close + gear) and Ask bar still available to retry.
- **Missing key:** unchanged (inline message + open settings).
- **Attachment without vision-capable model:** request still sent; if the endpoint rejects/ignores image parts, the normal error path surfaces it. Not gated client-side.
- **Large/unsupported files:** cap total attachment size and restrict picker to image + common text types; oversize selections are dropped with an inline note. (Exact cap set during implementation; default ~20 MB total.)
- **Re-summon / new query:** clears pending attachments; one card, collapsed (no expand state to reset anymore).
- **Hit-test rects** valid only after a draw and only in the relevant state (close/gear/paperclip/chip-✕ default-empty otherwise), mirroring the existing `_gearRect = hasText ? default : gearRect` guard.

## 9. Testing
- **Core (xUnit):** text-only request still serializes string `content` (existing tests stay green); new tests assert the parts-array shape + system→user ordering when attachments are present; `AiAttachment`→content-part rendering (image data-URL + text inline).
- **Pure helpers:** loading-pill content-width measurement is a pure function of label + metrics (unit-testable); reveal offset/opacity/blur as functions of elapsed time remain testable.
- **Manual (per memory `overlay-manual-verify`, build Shell csproj alone per `shell-dll-lock-build`):** Alt+Space → submit → compact hugging pill ("Looking into it…"→"Working…") → morph to one card → right-aligned question bubble + answer reveal (blur/rise/rebound) → ✕ closes, ⚙ opens settings → paperclip attaches a file (chip appears, ✕ removes) → submit with an image and confirm it reaches the model.

## 10. Risks / notes
- **Removing expand** touches several `CompositorHost` sites; verify the re-morph edge-detection and Looking-phase reset still behave once the `_expanded` branch is gone.
- **`IFileOpenDialog`** COM interop is new for this codebase; follow the existing COM-interop idioms in `Win32.cs`/`Interop`. Run the dialog so it doesn't block the render/message loop.
- **Multimodal request** must keep the text-only path byte-compatible so existing tests and behavior are untouched.
- **Bubble vs. reveal scoping** — ensure the question bubble draw path is fully separate from `DrawAnswerRows` so the reveal never touches it.

## 11. Process note (user preference)
Per `HANDOFF.md`, the user prefers **subagents for substantial implementation** and this **spec used directly as the plan** (skip the formal writing-plans flow). After spec review, implementation proceeds via subagents against this document.
