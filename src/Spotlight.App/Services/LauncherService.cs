using System.Diagnostics;
using System.Runtime.Versioning;
using Spotlight.App.Abstractions;
using Spotlight.Core.Models;

namespace Spotlight.App.Services;

/// <summary>
/// Launches an <see cref="AppEntry"/> and opens citation URLs. All operations
/// swallow exceptions and return false so the UI can stay open on failure.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class LauncherService : ILauncherService
{
    public bool Launch(AppEntry app)
    {
        if (app is null || string.IsNullOrWhiteSpace(app.LaunchTarget))
            return false;

        try
        {
            // Packaged/Store apps surface as a "shell:AppsFolder\{AUMID}" target
            // (or carry an AUMID). UseShellExecute lets the shell resolve these,
            // and it also handles .lnk shortcuts and plain .exe paths uniformly.
            var psi = new ProcessStartInfo
            {
                FileName = app.LaunchTarget,
                UseShellExecute = true,
            };

            using Process? proc = Process.Start(psi);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool OpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        // Only allow http/https to avoid launching arbitrary URI handlers.
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = uri.AbsoluteUri,
                UseShellExecute = true,
            };

            using Process? proc = Process.Start(psi);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
