# Liquid Glass Spotlight

A macOS-Spotlight–style launcher for **Windows 11**, built as a native **WinUI 3
(.NET 8, C#)** desktop app. Summon with **Alt+Space**, fuzzy-search your installed
apps and launch them, or type a question to get a **web-search-grounded "Ask AI"**
answer with source citations via any **OpenAI-compatible** Chat Completions endpoint.

See the full design in [`docs/superpowers/specs/2026-06-13-liquid-glass-spotlight-design.md`](docs/superpowers/specs/2026-06-13-liquid-glass-spotlight-design.md).

## Solution layout

```
LiquidSpotlight.sln
├─ src/Spotlight.Core/        # Pure .NET 8 logic, no UI — unit-testable
│  ├─ Indexing/               #   AppIndexService (.lnk + shell:AppsFolder), FuzzyMatcher
│  ├─ Routing/                #   QueryRouter (apps vs. Ask AI decision)
│  ├─ Ai/                     #   AiService (OpenAI-compatible SSE stream) + OpenAiSseParser
│  ├─ Settings/               #   SettingsModel + SettingsValidator
│  ├─ Models/                 #   AppEntry, RouterResult, AiStreamEvent, Citation
│  └─ Abstractions/           #   IAppIndexService, IAiService, IAiConfig
├─ src/Spotlight.App/         # WinUI 3 (Windows App SDK 1.6) — UI + Win32 glue
│  ├─ MainWindow.xaml(.cs)    #   Frameless, transparent, acrylic glass window
│  ├─ ViewModels/             #   MainViewModel (debounced routing + AI streaming)
│  ├─ Views/SettingsFlyout    #   API key / base URL / model / hotkey editor
│  ├─ Styles/GlassStyles.xaml #   Liquid-glass brushes, pill + chip styles
│  ├─ Services/               #   HotkeyService, LauncherService, SettingsService (DPAPI), IconExtractor
│  └─ Abstractions/           #   App-side service interfaces
└─ tests/Spotlight.Core.Tests/ # xUnit: fuzzy ranking, routing, SSE/citation parsing
```

## Prerequisites

This environment has only the .NET **runtimes** installed — to build you need:

1. **.NET 8 SDK** — https://dotnet.microsoft.com/download/dotnet/8.0
   (`global.json` pins the 8.0 band with `latestFeature` roll-forward.)
2. **Windows App SDK / WinUI 3 tooling.** Easiest path is **Visual Studio 2022
   (17.10+)** with the **".NET Desktop Development"** workload and the
   **"Windows App SDK C# Templates"** component. CLI-only is also possible — the
   `Microsoft.WindowsAppSDK` NuGet (1.6.x) is restored automatically; you also need
   the **Windows 10 SDK (10.0.19041+)**.
3. Windows 11 (the UI/Win32 features — acrylic, global hotkey, DPAPI, icon
   extraction — are Windows-only and verified manually).

## Build & run

```powershell
# from the repo root
dotnet restore LiquidSpotlight.sln

# Run the Core unit tests (no Windows/UI needed)
dotnet test tests/Spotlight.Core.Tests/Spotlight.Core.Tests.csproj

# Run the app (x64; use win-arm64 on ARM devices)
dotnet run --project src/Spotlight.App/Spotlight.App.csproj -c Debug -p:Platform=x64
```

> In Visual Studio: open `LiquidSpotlight.sln`, set **Spotlight.App** as the startup
> project, pick the **x64** platform, and press **F5**.

## First-run configuration

1. Press **Alt+Space** to summon the bar.
2. Open the **Settings** (gear) flyout and enter:
   - **API key** — stored encrypted at rest via Windows **DPAPI** (never plaintext, never logged).
   - **Base URL** — default `https://api.openai.com/v1`. Point it at OpenRouter
     (`...:online` models), Perplexity (`sonar`), a local server, etc.
   - **Model** — default `gpt-4o-mini-search-preview` (a web-search-capable model).
   - **Hotkey** — default `Alt+Space`.

Settings live at `%AppData%\LiquidSpotlight\settings.json` and are git-ignored.

## Usage

- **Launch an app:** type to filter, `↑/↓` to select, `Enter` to launch the top match.
- **Ask AI:** type a question and press `Shift+Enter` (or `Enter` when no app matches).
  The answer streams in with a blinking caret; sources appear as clickable citations.
- **Dismiss:** `Esc`, click away (hide-on-blur), or press the hotkey again.

## Notes for reviewers / known manual-verification points

- `DesktopAcrylicBackdrop` is assigned directly (WinAppSDK 1.6) with a translucent
  brush fallback if backdrop setup fails.
- The global hotkey is delivered by subclassing the window's `WndProc`
  (`SetWindowLongPtr` + `WM_HOTKEY`); confirm focus/activation on your machine.
- Icon extraction uses `IShellItemImageFactory::GetImage` and hand-encodes a 32bpp
  BMP — verify alpha rendering on your display.
- DPAPI is called via P/Invoke (`CryptProtectData`/`CryptUnprotectData`, CurrentUser)
  to avoid an extra NuGet dependency.
