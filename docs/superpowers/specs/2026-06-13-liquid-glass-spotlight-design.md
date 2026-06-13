# Liquid Glass Spotlight for Windows — Design Spec

**Date:** 2026-06-13
**Status:** Approved design, ready for implementation planning

## Summary

A macOS-Spotlight–style launcher for **Windows 11**, built as a **native WinUI 3
(.NET 8, C#) desktop app**. It recreates the "liquid glass" aesthetic from the
reference screenshot (a pill-shaped search bar whose top is near-black and whose
bottom fades into a translucent glass panel, over an icon grid with category
chips). Typing filters the user's real installed Windows applications and launches
the selected one. Typing a question instead routes to an **"Ask AI"** action that
streams a **web-search-grounded** answer with source citations, served through an
**OpenAI-compatible** Chat Completions endpoint.

## Goals

- Native, lightweight, fast-to-summon launcher (no Electron / bundled browser).
- Faithful reproduction of the reference "liquid glass" look using native
  Windows 11 Acrylic + custom XAML/Composition brushes.
- Real app search over the user's installed Windows applications, with launch.
- "Ask AI" with live web search and inline citations via an OpenAI-compatible API.
- Spotlight-style summon/dismiss UX (global hotkey, hide-on-blur, Esc).

## Non-Goals

- macOS / cross-platform support (Windows 11 only for this iteration).
- A general chat history / multi-turn conversation UI (single-shot Q→A per query).
- Plugin system, theming engine, or settings beyond what's required below.

## Decisions (from brainstorming)

| Topic | Decision |
|-------|----------|
| App search source | Real filesystem — installed Windows apps |
| Target OS | Windows 11 (the user's machine) |
| Framework | Native **WinUI 3 (Windows App SDK), .NET 8, C#** |
| UI rendering | XAML + Composition; **no web/Electron** |
| Glass material | `DesktopAcrylicController` backdrop + custom gradient/highlight brushes |
| AI provider | **OpenAI-compatible** Chat Completions (NOT Anthropic) |
| AI endpoint | **Configurable** base URL + model + key (defaults to `api.openai.com`) |
| Web search | `web_search_options` param; citations from message `annotations` (url_citation) |
| Query routing | Live app filter + always-present "Ask AI" row |
| Activation | Global hotkey **Alt+Space** + hide-on-blur + Esc |
| API key storage | Settings flyout, encrypted at rest via Windows **DPAPI** |

## Architecture

Single frameless, transparent, always-on-top, centered window. Logic is split
into focused services so each has one responsibility, a clear interface, and is
unit-testable in isolation. Pure-logic services live in a **`Spotlight.Core`**
class library (no WinUI dependency) so they can be tested with xUnit; Win32/UI
glue lives in the **`Spotlight.App`** WinUI project.

### Components

**`Spotlight.Core` (testable, no UI):**

- **`AppIndexService`** — Builds and caches an index of installed apps:
  - Enumerates Start Menu `.lnk` shortcuts from
    `%ProgramData%\Microsoft\Windows\Start Menu\Programs` and
    `%AppData%\Microsoft\Windows\Start Menu\Programs`.
  - Enumerates UWP/Store apps via the `shell:AppsFolder` known folder.
  - Stores `AppEntry { DisplayName, LaunchTarget, AppUserModelId?, IconRef }`.
  - Exposes `IReadOnlyList<AppEntry> Search(string query)` using a fuzzy matcher
    (subsequence + prefix/word-boundary scoring) ranked by score then name.
- **`QueryRouter`** — Pure function deciding presentation for a query:
  - Returns `RouterResult { FilteredApps, AskAiSuggested, DefaultAction }`.
  - `DefaultAction = LaunchTopApp` when app matches exist, else `AskAi`.
  - "Ask AI" row is *always* offered regardless of matches.
- **`AiService`** — OpenAI-compatible client:
  - Config: `BaseUrl`, `Model`, `ApiKey` (all injected).
  - `IAsyncEnumerable<AiStreamEvent> AskAsync(string question, CancellationToken)`.
  - POSTs to `{BaseUrl}/chat/completions` with `stream: true` and
    `web_search_options` enabled; reads the SSE delta stream.
  - Emits `TokenDelta` events (answer text) and a final `Citations` event parsed
    from message `annotations` of type `url_citation`
    (`{ title, url, start_index, end_index }`).
  - Tolerant parsing: providers that omit `annotations` simply yield no sources;
    answer text still streams. Network/HTTP errors surface as an `Error` event.
- **`SettingsModel`** — `{ ApiKey, BaseUrl, Model, Hotkey }` plus validation.

**`Spotlight.App` (WinUI 3, Win32/UI glue):**

- **`HotkeyService`** — Registers a global hotkey via Win32 `RegisterHotKey`
  (default **Alt+Space**), raises an event to show/center/focus the window.
- **`LauncherService`** — Launches an `AppEntry`: `.lnk` via `Process.Start`
  with `UseShellExecute`; AppsFolder items via `shell:AppsFolder\<AUMID>`.
- **`SettingsService`** — Persists `SettingsModel` to
  `%AppData%\LiquidSpotlight\settings.json`, with `ApiKey` encrypted using
  `ProtectedData` (DPAPI, `CurrentUser` scope). Never logs the key.
- **`MainWindow`** — Frameless transparent window; hosts the bar + panel;
  wires text input → debounced `QueryRouter` → view state; handles Enter /
  Shift+Enter / Esc; hides on `Deactivated` (blur).
- **`SettingsFlyout`** — Small UI to enter/edit API key, base URL, model.

### Liquid glass rendering

- **Window backdrop:** `DesktopAcrylicController` (Acrylic system backdrop) on a
  transparent, frameless window.
- **Search bar:** XAML `Border` (rounded 33px) with a vertical
  `LinearGradientBrush` from near-black `#0C0C0E` (top) → translucent
  `#46484C` ~30% (bottom), an inner top white rim highlight, and a soft drop
  shadow (`ThemeShadow` / Composition shadow).
- **Results panel:** translucent dark `Border` (rounded 30px) with a
  Composition `GaussianBlur` backdrop layer + saturation tint to deepen the glass
  beyond plain Acrylic, plus inner rim highlight.
- **Icons/chips:** category chips as pill `Border`s (active = brighter fill);
  app icons rendered from each app's extracted icon (`SHGetFileInfo` /
  `IShellItemImageFactory`) on a rounded tile.

### Animations (Composition API)

- **Summon:** window opacity 0→1, bar scale 0.96→1.0, panel translateY/opacity
  expand — spring easing (~250ms).
- **Dismiss:** reverse, faster (~150ms).
- **State switch (apps ⇄ AI answer):** cross-fade panel content.
- **Answer streaming:** append tokens; a blinking caret while streaming.

## Data flow

```
Alt+Space ─► HotkeyService ─► show+center+focus window
   │
User types ─► debounce(~120ms) ─► QueryRouter.Route(query, AppIndexService)
   │                                   │
   ├─ apps matched ─► render filtered grid; Enter ─► LauncherService.Launch(top)
   │                                   │
   └─ "Ask AI" row (always)            │
        ▲ Shift+Enter, or Enter when no app match
        └─► AiService.AskAsync(query) ─► stream TokenDelta ─► answer pane
                                       └─► Citations ─► sources list (clickable)
Esc / blur ─► hide window
```

## Configuration & secrets

- Settings stored at `%AppData%\LiquidSpotlight\settings.json`.
- `ApiKey` encrypted with DPAPI (`ProtectedData.Protect`, `CurrentUser`).
- `BaseUrl` default `https://api.openai.com/v1`; `Model` default a web-search
  capable model (user-editable to target OpenRouter `:online`, Perplexity
  `sonar`, a local server, etc.).
- No secret ever committed to source or written in plaintext.

## Error handling

- **No API key set:** "Ask AI" row prompts to open Settings instead of calling.
- **AI request failure / timeout:** answer pane shows a concise error with retry;
  no crash; request is cancellable (new query cancels in-flight call).
- **App index empty / scan error:** fall back gracefully; "Ask AI" still works.
- **Launch failure:** brief inline error, window stays open.

## Testing

- **xUnit** tests in `Spotlight.Core.Tests`:
  - `AppIndexService` fuzzy ranking (known inputs → expected ordering).
  - `QueryRouter` decisions (matches → LaunchTopApp; no matches → AskAi; Ask AI
    always present).
  - `AiService` SSE/stream parsing and `url_citation` annotation extraction
    against recorded fixture payloads (no live network).
- UI/Win32 glue (hotkey, acrylic, launch, blur-hide) verified manually on
  Windows 11.

## Open implementation notes

- Confirm a sensible default web-search-capable model string at build time; keep
  it user-overridable since availability shifts across providers.
- Icon extraction performance: index lazily / cache to disk if first-run scan is
  slow on large app sets.
