using Spotlight.Core.Models;

namespace Spotlight.Core.Indexing;

/// <summary>
/// Pure, allocation-light classifier that assigns a best-effort category to an
/// <see cref="AppEntry"/> based on its <see cref="AppEntry.DisplayName"/> (and,
/// optionally, its <see cref="AppEntry.LaunchTarget"/> / <see cref="AppEntry.IconRef"/>).
/// No I/O; never throws.
/// </summary>
/// <remarks>
/// <para>
/// Classification is keyword-based: each category owns a set of case-insensitive
/// substrings. The classifier iterates <see cref="Categories"/> in declaration
/// order and returns the first matching category name (first-match-wins).
/// Unrecognised apps return <see langword="null"/> and appear only under the
/// UI-layer "All" tab.
/// </para>
/// <para>
/// Category order is intentional — more-specific categories (e.g. Developer)
/// are tested before broader ones (e.g. Productivity) so that "Visual Studio Code"
/// → Developer rather than an accidental Productivity hit.
/// </para>
/// </remarks>
public sealed class AppCategoryClassifier
{
    // -------------------------------------------------------------------------
    // Category definitions — order matters (first-match-wins).
    // -------------------------------------------------------------------------

    private static readonly CategoryDef[] Definitions =
    [
        new("Developer",
        [
            "visual studio", "vscode", "code", "terminal", "git",
            "docker",
            // NOTE: "node.js"/"nodejs" instead of bare "node" to avoid false-positives
            // on unrelated names like "Node-RED" or "NodeMCU".
            "node.js", "nodejs",
            "python", "vim", "intellij", "pycharm",
            "sdk", "powershell", "wsl", "postman", "insomnia",
            "android studio", "xcode", "sublime text", "atom",
        ]),

        new("Creativity",
        [
            "photoshop", "illustrator", "premiere", "after effects",
            "lightroom", "blender", "figma", "gimp", "inkscape",
            "audacity", "davinci", "affinity", "canva", "procreate",
            "sketch", "zbrush",
        ]),

        new("Communication",
        [
            "slack", "teams", "discord", "zoom", "outlook",
            "telegram", "whatsapp", "skype", "signal", "mail",
            "thunderbird", "webex",
        ]),

        new("Games",
        [
            "steam", "epic games", "game", "riot", "xbox",
            "minecraft", "battle.net", "gog galaxy", "origin",
        ]),

        new("Media",
        [
            "spotify", "vlc", "netflix", "itunes", "music",
            "video", "player", "plex", "kodi", "winamp",
            "amazon music", "tidal", "youtube",
        ]),

        new("Web",
        [
            "chrome", "firefox", "edge", "opera", "brave",
            "safari", "vivaldi", "tor browser",
        ]),

        new("Productivity",
        [
            "word", "excel", "powerpoint", "notion", "obsidian",
            "office", "onenote", "acrobat", "pdf", "calendar",
            "todoist", "trello", "evernote", "libreoffice",
            "writer", "impress",
        ]),

        new("Utilities",
        [
            "settings", "calculator", "notepad", "control panel",
            "task manager", "cleaner", "antivirus", "backup",
            "registry", "defrag", "disk", "winrar", "7-zip",
            "everything", "powertoys",
        ]),
    ];

    // -------------------------------------------------------------------------
    // Public API
    // -------------------------------------------------------------------------

    // Pre-built static list — allocated once, shared across all instances (allocation-light).
    private static readonly IReadOnlyList<string> _categories =
        Array.AsReadOnly(Definitions.Select(d => d.Name).ToArray());

    /// <summary>
    /// Ordered list of category names this classifier can assign.
    /// Does <em>not</em> include <c>"All"</c> — the UI layer prepends that tab.
    /// </summary>
    public IReadOnlyList<string> Categories => _categories;

    /// <summary>
    /// Returns the best-effort category for <paramref name="app"/>, or
    /// <see langword="null"/> when no keyword matches (the app appears only
    /// under "All"). Never throws.
    /// </summary>
    /// <param name="app">The app entry to classify.</param>
    public string? Classify(AppEntry app)
    {
        if (string.IsNullOrWhiteSpace(app?.DisplayName))
            return null;

        // Build a composite search string: DisplayName + optional exe hint from
        // LaunchTarget / IconRef. This lets, e.g., "code.exe" reinforce Developer
        // even when DisplayName is ambiguous, without being required.
        var searchText = BuildSearchText(app.DisplayName, app.LaunchTarget, app.IconRef);

        foreach (var def in Definitions)
        {
            foreach (var keyword in def.Keywords)
            {
                if (searchText.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                    return def.Name;
            }
        }

        return null;
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    /// <summary>
    /// Concatenates the display name with optional path/exe hints so that a
    /// single <see cref="string.Contains"/> pass covers all signals.
    /// </summary>
    private static string BuildSearchText(string displayName, string? launchTarget, string? iconRef)
    {
        // For most apps DisplayName alone is sufficient.  We append the filename
        // stem of LaunchTarget/IconRef only when present to avoid false positives
        // from full path segments (e.g. "C:\Program Files\...").
        if (string.IsNullOrWhiteSpace(launchTarget) && string.IsNullOrWhiteSpace(iconRef))
            return displayName;

        var sb = new System.Text.StringBuilder(displayName.Length + 32);
        sb.Append(displayName);

        AppendFileStem(sb, launchTarget);
        AppendFileStem(sb, iconRef);

        return sb.ToString();
    }

    private static void AppendFileStem(System.Text.StringBuilder sb, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            var stem = System.IO.Path.GetFileNameWithoutExtension(path);
            if (!string.IsNullOrWhiteSpace(stem))
            {
                sb.Append(' ');
                sb.Append(stem);
            }
        }
        catch
        {
            // Path.GetFileNameWithoutExtension can throw on invalid characters;
            // silently ignore — classification is best-effort.
        }
    }

    // -------------------------------------------------------------------------
    // Private record
    // -------------------------------------------------------------------------

    /// <summary>
    /// Holds a category's display <see cref="Name"/> and the ordered set of
    /// case-insensitive <see cref="Keywords"/> used to match it. Declaration
    /// order of <see cref="AppCategoryClassifier.Definitions"/> determines
    /// first-match-wins priority; more-specific categories must appear first.
    /// </summary>
    private sealed record CategoryDef(string Name, string[] Keywords);
}
