# Liquid Glass — "Apple Feel" Rim Material Refinement

**Date:** 2026-06-14
**Branch:** `feat/native-rebuild`
**Scope:** PROBLEM A (the "Apple feel"), specifically the user's choice **C** — *"the
edge/rim doesn't look like a real lit 3D glass bead."* Latency (PROBLEM B) is out of scope.

## Reference

- **Current:** dark pill; refraction visible only where the backdrop has contrast; rim
  reads as a flat slab edge, not a lit bead. Body is too dark.
- **Target:** Apple macOS dock glass — a **bright lit rim bead** that glows continuously
  around the whole perimeter, a crisp specular catch on the top edge, the colorful
  background **magnified and bent** into the rim with a prismatic fringe, and a
  **near-clear bright center**. The pane floats (drop shadow).

## Diagnosis (why the current shader doesn't read as Apple)

The material model is largely present already (`RefractionShader.cs`): squircle SDF,
height-field bevel, chromatic dispersion, iridescent rim, content-adaptive tint, a
directional specular + bead + inner shadow. The gap is **structural lighting + value**,
not missing features:

1. **Body too dark.** `AdaptStrength` darkens the tint over bright content and the base
   tint alphas sit high enough that the panel reads as a dark slab. Apple's glass is
   bright/clear — the backdrop should come through vividly in the center.
2. **Rim is half-lit.** Lighting is purely directional (`env = 0.5 + 0.5*facing`) plus an
   inner shadow on the unlit side. That makes one side of the rim dark → it reads as a
   slab edge. Real glass edges brighten **omnidirectionally at grazing angle (Fresnel)**;
   the bright bead is Fresnel, the *glint* is the directional specular on top.
3. **Edge lensing too weak/uniform.** The rim should visibly **magnify** the backdrop
   (pull it inward and enlarge it) so the bead looks like a thick rounded lens.

## Design — Approach 1: physically-grounded rim (height-field + Fresnel)

All changes live in `RefractionShader.cs` (the HLSL string compiled at runtime by
`GlassRenderer`) plus the matching `RefractionParams` struct + `public` tunable fields in
`GlassRenderer.cs`. Everything stays a **live cbuffer tunable** so we iterate against
screenshots.

### 1. Fresnel rim bead (the core fix for C)
Add an omnidirectional edge-brightening term driven by the bevel `edge` factor (already
computed), independent of `LightDir`:

```
fresnel = pow(edge, FresnelPower) * FresnelStrength;   // bright at rim, 0 on plateau
```

The rim glow = `fresnel` (omnidirectional bead) **+** the existing directional `spec`
(the light-source catch). The directional **inner shadow stays but is reduced**, so the
unlit side reads as "slightly less bright glass," not "dark slab edge."

New tunables: `FresnelStrength` (default ~0.5), `FresnelPower` (default ~3).

### 2. Brighter, clearer body
- Lower default tint alphas (`TintTopA`, `TintBottomA`) so the center is near-clear.
- Make adaptive tint **gentler** and **two-sided about a higher pivot**: only mild
  darkening over very bright content; keep a small lift over dark content for legibility.
- Net effect: a bright pane that shows the backdrop, with the drama in the rim.

### 3. Stronger, smoother edge lensing / magnification
- Increase rim displacement (`DispStrength`) and make the bevel magnify inward (scale the
  refraction offset so the rim enlarges the backdrop a touch — a thick-lens read).
- Keep chromatic dispersion concentrated at the rim (already keyed to `dispBevel`).

### 4. Outer drop shadow (so it floats) — cheap, high impact
Add a Composition `DropShadow` on the pill's `SpriteVisual` in `CompositorHost` /
`GlassRenderer` host setup (blur ~30, dark ~0.35α, offset-Y ~16). Pure composition, no
shader change. If the SpriteVisual structure makes this awkward, defer — it is additive
polish, not the core of C.

### 5. Environment-ramp polish (optional, last)
A faint "catches the room" gradient on the rim (a subtle cool→warm or top-bright ramp on
the Fresnel term), only if iterations show the bead still looks too uniform/plastic.

## Constraints / non-goals

- **Do not** rewrite the pipeline or touch capture/latency (PROBLEM B).
- Keep the constant-buffer layout in **exact 16-byte lockstep** between the HLSL `cbuffer`
  and the C# `RefractionParams` struct (each float4 boundary is commented — preserve it;
  add new fields in a padded row).
- Premultiplied-alpha output for the composition surface must be preserved.
- All new knobs are `public` fields on `GlassRenderer` with sensible defaults.

## Iteration loop (per user working preferences)

1. Make a focused, coherent change (not random number nudging).
2. Build; hand the user the exe (`run.ps1` / `dotnet run`).
3. User runs it and shares a screenshot (Claude cannot judge "feel" — always verify by
   screenshot, never self-assess the look).
4. Adjust tunables / model based on the screenshot. Repeat.

Subagents may be used to explore divergent looks in parallel, but the core edit is driven
directly so screenshot feedback stays coherent across rounds.

## Success criteria

Against the Apple reference, the pill reads as: a **bright continuous lit rim bead**, a
**near-clear bright center** showing the live backdrop, **magnified/bent prismatic edge
lensing**, and the pane **floating** off the desktop — confirmed by the user on their
hardware via screenshot.
