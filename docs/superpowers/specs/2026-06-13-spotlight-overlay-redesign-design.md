# Liquid Glass Spotlight — Overlay Redesign

**Date:** 2026-06-13
**Status:** Design — pending user approval
**Supersedes UI portions of:** `2026-06-13-liquid-glass-spotlight-design.md` (core engine, indexing, AI, settings all unchanged)

## 1. Goal

Turn the current rectangular acrylic *window* into a true floating **overlay** that behaves like macOS 27 Spotlight:

- **At rest:** a single narrow floating glass **pill** (`✦ Search or Ask 🎤`). Nothing else on screen — no taskbar entry, no window chrome, no permanent results layout.
- **On typing:** a **separate** glass **drawer** *blooms* out from the pill — a circle that grows continuously into the panel — showing either an **app icon grid** (with category tabs) or a streaming **Ask AI** answer.
- **Disconnected surfaces:** the pill and the drawer are two independent floating sheets of glass with a small gap; they are visually joined only during the bloom/collapse transition.
- **Material:** custom **liquid glass** rendered with `Windows.UI.Composition` (per-surface backdrop blur + saturation + tint + specular rim), not the flat full-window system acrylic.
- **Motion:** snappy, Apple-like, continuous. Default spring/ease, ~0.3–0.4s open.

Non-goals (unchanged from base app, explicitly out of scope here): app indexing, fuzzy matching, the OpenAI-compatible AI engine, settings/DPAPI storage, the global hotkey. The mic glyph is **decorative only** (no speech recognition).

## 2. What gets removed

From `MainWindow.xaml` today:
- The always-visible vertical `StackPanel` of **pill + Apps/Web/AI chips + results panel** ("the bottom layout thing").
- The static `EmptyHint`, the "Ask AI ⇧⏎" hint text, and the category chip row.
- `DesktopAcrylicBackdrop` (full-window rectangle) — replaced by transparent window + per-surface composition glass.

Kept: settings gear (moved into the pill, compact), keyboard routing, debounce, summon/dismiss lifecycle, all of `Spotlight.Core` and the ViewModel contract.

## 3. Visual layout & geometry

All sizes in DIPs (scaled by monitor rasterization factor as today).

| Element | Spec |
|---|---|
| Pill | width **440**, height **56**, corner radius **28** (full pill) |
| Gap (pill → drawer) | **6** |
| Drawer | width **520**, max-height **460**, corner radius **24** |
| Window | transparent, sized to hold pill + max drawer; centered horizontally, **~28%** from top of the cursor's monitor work area |
| Position | pill top-anchored; drawer grows downward from just under the pill |

The pill is horizontally centered; the drawer is centered under it (drawer is wider than the pill, like the macOS reference).

## 4. Liquid-glass material (Composition)

A reusable helper builds the material for any rounded surface. Per surface:

1. **Backdrop blur** of the desktop behind the surface: `Compositor.CreateBackdropBrush()` → Win2D effect graph:
   - `GaussianBlurEffect` (blur ~30–40px)
   - `SaturationEffect` (~1.6) for the vivid "liquid" look
   - tint: composite over `GlassBaseColor` at ~0.55 alpha (vertical near-black→grey gradient, reusing `GlassStyles` colors)
2. **Specular rim:** a 1px top-weighted white inner highlight (reuse `RimHighlightBrush`) + soft bottom shade.
3. **Drop shadow:** `Compositor.CreateDropShadow` (blur ~30, dark, offset Y ~16).
4. **Sheen (optional, Tier 2):** a faint diagonal moving highlight via an animated gradient `CompositionLinearGradientBrush`.

This requires adding the **`Microsoft.Graphics.Win2D`** NuGet package (the source of `GaussianBlurEffect` etc.), referenced from the composition effect graph.

> **Honest limit:** true Apple "liquid glass" edge *refraction* (light-bending at the rim) has no native Composition primitive. We approximate convincingly with blur + saturation + specular + sheen. The spec does not promise literal refraction.

## 5. The bloom animation (approved motion)

**Open (pill → drawer):** one continuous morph, no dwell, no circle-then-expand hand-off. A single visual starts as an **18px circle** fused to the pill's underside and grows — *simultaneously* animating size, vertical offset, and corner radius — into the full **520×(content) / radius 24** drawer. Single ease-out, Apple curve `cubic-bezier(0.2, 0.7, 0.3, 1)` (Composition cubic-bezier easing or a tuned spring with damping ~0.85, minimal overshoot ≤ ~6px). Duration ~**320–400ms**.

**Content:** app grid / answer fades + slides up 4px, starting at ~70% of the bloom (so it lands as the drawer settles).

**Collapse (dismiss / cleared query):** the reverse on the same curve, faster (~220ms): drawer shrinks back to the circle and re-absorbs into the pill, then the window hides.

**Two-tier liquid join:**
- **Tier 1 (must-have, low risk):** the continuous bloom morph above (animated `Size`/`Offset`/`CornerRadius` on a rounded-rect composition visual). This alone reads as a liquid bloom and is what was approved in the mockup.
- **Tier 2 (enhancement, higher risk):** a true **metaball bridge** between pill and drawer during the first ~120ms — render both silhouettes into a shared `LayerVisual`, apply `GaussianBlur` + an alpha-threshold `ColorMatrixEffect` so they connect/snap like the CSS `goo` filter. Crisp glass + content render in a separate unfiltered layer above. Gated behind a verification spike; if tuning fights the translucent glass, ship Tier 1.

Re-summon resets to the pill; the pill itself gets a subtle scale 0.96→1 spring on summon (kept from today).

## 6. States & content (ViewModel reuse)

`MainViewModel` and its `ViewState` enum are reused as-is. The drawer's content is selected by `State`:

- **`Empty`** → drawer closed (collapsed to pill). This is the key behavior change: empty query shows *only the pill*.
- **`Apps`** → app **icon grid** in the drawer. Each cell: rounded icon tile (lazy-loaded via existing `IconLoader`) + name label. Keyboard selection highlights a cell; Enter launches. The existing always-appended "Ask AI" row becomes a pinned **"Ask AI" cell/affordance** at the end of the grid (Enter on it, or Shift+Enter anywhere, runs Ask AI).
- **`AiAnswer`** → streaming answer text + blinking caret + sources (reuse existing markup, restyled into the drawer).
- **`Error`** → message + Retry, inside the drawer.

**Category tabs (option A):** a tab row at the top of the **Apps** drawer (`All` + categories). Categorization is **best-effort** from a small built-in keyword→category map (e.g. Photoshop/Illustrator→Creativity, VS/terminal→Developer); unclassified apps appear under `All` only. Tabs filter the visible grid; `All` is default and selected on each summon. *This is the one area I'm flagging for your review (§9)* — it's cosmetic chrome and can be dropped to "All only" if you'd rather not have heuristic buckets.

## 7. Overlay window (transparency)

The window must be a true transparent overlay so only the glass surfaces are visible:

- Frameless, borderless, always-on-top, non-resizable (already configured).
- **No system backdrop**; root `Background = Transparent`.
- **Not shown in taskbar / Alt-Tab:** set `OverlappedPresenter`/`AppWindow` `IsShownInSwitchers = false` (new).
- Hide-on-blur and Esc-to-dismiss (already configured).

> **#1 technical risk:** per-pixel window transparency in WinUI 3 desktop is not on by default. Primary approach: transparent composition root with the surfaces as composition visuals; if the SDK renders the empty area opaque, enable layered-window alpha via Win32 interop (`WS_EX_LAYERED`) on our HWND. **This gets an early verification spike (first plan task)** before the rest is built, with the documented fallback being a single near-invisible full-window acrylic if true transparency is unreachable on the target runtime.

## 8. Affected files

- `src/Spotlight.App/MainWindow.xaml` — replace the static stack with: transparent root, the pill, and a separate drawer host whose visual is animated.
- `src/Spotlight.App/MainWindow.xaml.cs` — transparency setup, `IsShownInSwitchers=false`, remove `DesktopAcrylicBackdrop`, the bloom open/collapse animations, drive drawer open/close from `State`.
- `src/Spotlight.App/Styles/GlassStyles.xaml` — pill/drawer/grid-cell/tab styles; new radii; keep the color palette.
- **New** `src/Spotlight.App/Composition/LiquidGlass.cs` (or similar) — composition material + bloom animation helpers (isolated, testable surface for the effect graph).
- **New** app-grid + category tab UI (template/control) and a small `AppCategoryClassifier` (keyword map) in `Spotlight.Core` (unit-testable).
- `src/Spotlight.App/Spotlight.App.csproj` — add `Microsoft.Graphics.Win2D`.
- `.gitignore` — add `.superpowers/`.

`Spotlight.Core` (indexing, routing, AI, settings) is otherwise untouched; its tests keep passing.

## 9. Open item for your review

**Category tabs** (§6): keep the best-effort heuristic category buckets, or simplify the Apps drawer to a single grid with no tabs ("All" only)? Default in this spec is to keep them as cosmetic chrome with a heuristic map. Tell me if you'd prefer to drop them.

## 10. Risks & mitigations

| Risk | Mitigation |
|---|---|
| WinUI 3 window transparency | Early spike task; layered-window interop fallback; documented worst-case acrylic fallback |
| Metaball goo over translucent glass | Two-tier design — Tier 1 bloom ships regardless; goo is gated behind a spike |
| Win2D effect graph perf on summon | Build/cache the effect brushes once; animate only transform/size/radius |
| Heuristic categorization wrong/missing | Best-effort, `All` always complete; flagged for removal in §9 |
