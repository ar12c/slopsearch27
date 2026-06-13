using Spotlight.Core.Models;
using Spotlight.Core.Settings;

namespace Spotlight.App.Abstractions;

/// <summary>Raised when the global summon hotkey is pressed.</summary>
public interface IHotkeyService : IDisposable
{
    /// <summary>Fired (on the UI thread) when the registered hotkey is pressed.</summary>
    event EventHandler? HotkeyPressed;

    /// <summary>
    /// Register the global hotkey for <paramref name="windowHandle"/> (the app's HWND).
    /// Returns false if registration failed (e.g. the combo is already taken).
    /// </summary>
    bool Register(IntPtr windowHandle, string hotkeyGesture);

    /// <summary>Remove the current registration, if any.</summary>
    void Unregister();
}

/// <summary>Launches an indexed <see cref="AppEntry"/>.</summary>
public interface ILauncherService
{
    /// <summary>
    /// Launch the app. Returns false (without throwing) on failure so the UI can
    /// show a brief inline error and stay open.
    /// </summary>
    bool Launch(AppEntry app);

    /// <summary>Open a citation/source URL in the default browser. Returns false on failure.</summary>
    bool OpenUrl(string url);
}

/// <summary>Loads and persists <see cref="SettingsModel"/> with the API key encrypted at rest.</summary>
public interface ISettingsStore
{
    /// <summary>Load settings (with API key decrypted). Returns defaults if none saved.</summary>
    SettingsModel Load();

    /// <summary>Persist settings, encrypting the API key with DPAPI (CurrentUser).</summary>
    void Save(SettingsModel settings);
}

/// <summary>Resolves an <see cref="AppEntry.IconRef"/> to icon pixel bytes (PNG/BMP) for the UI.</summary>
public interface IIconExtractor
{
    /// <summary>
    /// Return icon bytes for the entry, or null if none could be extracted.
    /// Implementations should cache to avoid repeated shell calls.
    /// </summary>
    Task<byte[]?> GetIconAsync(AppEntry app, int sizePx, CancellationToken cancellationToken = default);
}
