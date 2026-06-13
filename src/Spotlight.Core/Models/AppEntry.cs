namespace Spotlight.Core.Models;

/// <summary>
/// One launchable application discovered by <c>AppIndexService</c>.
/// </summary>
/// <param name="DisplayName">Human-friendly name shown in the UI (e.g. "Visual Studio Code").</param>
/// <param name="LaunchTarget">
/// What to hand to the launcher. For Start-Menu shortcuts this is the absolute
/// path to the <c>.lnk</c> file. For Store/UWP apps this is
/// <c>shell:AppsFolder\{AppUserModelId}</c>.
/// </param>
/// <param name="AppUserModelId">
/// The AUMID for packaged/Store apps, or <c>null</c> for plain shortcuts.
/// </param>
/// <param name="IconRef">
/// A reference the UI layer can resolve to an icon: a file path (for .lnk /
/// target .exe) or an AUMID. May be <c>null</c> when no icon source is known.
/// </param>
public sealed record AppEntry(
    string DisplayName,
    string LaunchTarget,
    string? AppUserModelId,
    string? IconRef);
