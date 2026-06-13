using System.Net.Http;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Spotlight.App.Abstractions;
using Spotlight.App.Converters;
using Spotlight.App.Services;
using Spotlight.App.ViewModels;
using Spotlight.Core.Ai;
using Spotlight.Core.Indexing;
using Spotlight.Core.Routing;
using Spotlight.Core.Settings;

namespace Spotlight.App;

/// <summary>
/// Application entry point + composition root. Wires the (separately authored)
/// Win32/Core services together by hand — no DI container — and hands the
/// assembled <see cref="MainViewModel"/> and services to the single hidden
/// <see cref="MainWindow"/> that the global hotkey summons.
/// </summary>
public partial class App : Application
{
    /// <summary>The single launcher window. Kept alive for the process lifetime.</summary>
    public static MainWindow? MainWindow { get; private set; }

    private HotkeyService? _hotkey;
    private SettingsAiConfig? _aiConfig;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // --- Services (concrete types authored by the services agent) ---------
        var settingsStore = new SettingsService();
        var launcher = new LauncherService();
        var iconExtractor = new IconExtractor();
        _hotkey = new HotkeyService();

        var index = new AppIndexService();
        var router = new QueryRouter();

        // Load persisted settings (API key decrypted) and adapt onto IAiConfig.
        SettingsModel settings = settingsStore.Load();
        _aiConfig = new SettingsAiConfig(settings);
        var ai = new AiService(_aiConfig, new HttpClient());

        // The window's DispatcherQueue is the UI thread the VM marshals onto.
        var dispatcher = DispatcherQueue.GetForCurrentThread();
        IconLoader.Initialize(iconExtractor, dispatcher);

        var vm = new MainViewModel(
            index,
            router,
            ai,
            launcher,
            dispatcher,
            settings.IsApiKeyConfigured);

        // Build the window hidden; it is summoned by the hotkey.
        MainWindow = new MainWindow(vm, _hotkey, settingsStore, _aiConfig, settings);
        MainWindow.InitializeHidden();

        // Build the app index in the background; the UI degrades gracefully
        // (empty results) until it completes.
        _ = index.BuildAsync();
    }
}
