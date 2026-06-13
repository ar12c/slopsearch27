using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Spotlight.App.Abstractions;
using Spotlight.App.Converters;
using Spotlight.App.ViewModels;
using Spotlight.App.Views;
using Spotlight.Core.Settings;
using Windows.Graphics;
using Windows.System;
using Windows.UI.Core;
using WinRT.Interop;

// Disambiguate types that exist in both the WinUI (Microsoft.UI.*) and the
// legacy UWP (Windows.*) namespaces imported above. We want the WinUI ones;
// VirtualKey / CoreVirtualKeyStates still resolve to their Windows.* sources.
using DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;
using WindowActivatedEventArgs = Microsoft.UI.Xaml.WindowActivatedEventArgs;

namespace Spotlight.App;

/// <summary>
/// The single frameless, transparent, always-on-top launcher window. Hidden at
/// rest; summoned by the global hotkey. Owns the summon/dismiss Composition
/// animations, the ~120ms query debounce, keyboard routing, and the Acrylic
/// system backdrop.
/// </summary>
public sealed partial class MainWindow : Window
{
    private const int WindowWidthDip = 720;

    public MainViewModel ViewModel { get; }

    private readonly IHotkeyService _hotkey;
    private readonly ISettingsStore _settingsStore;
    private readonly SettingsAiConfig _aiConfig;
    private SettingsModel _settings;

    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _debounceTimer;

    private AppWindow _appWindow = null!;
    private OverlappedPresenter? _presenter;
    private bool _settingsDialogOpen;

    public MainWindow(
        MainViewModel viewModel,
        IHotkeyService hotkey,
        ISettingsStore settingsStore,
        SettingsAiConfig aiConfig,
        SettingsModel settings)
    {
        ViewModel = viewModel;
        _hotkey = hotkey;
        _settingsStore = settingsStore;
        _aiConfig = aiConfig;
        _settings = settings;

        InitializeComponent();

        _dispatcher = DispatcherQueue.GetForCurrentThread();

        // Debounce: coalesce keystrokes for ~120ms before routing.
        _debounceTimer = _dispatcher.CreateTimer();
        _debounceTimer.Interval = TimeSpan.FromMilliseconds(120);
        _debounceTimer.IsRepeating = false;
        _debounceTimer.Tick += (_, _) => ViewModel.OnQueryChanged(QueryBox.Text);

        ConfigureWindowChrome();
        ApplyBackdrop();
        WireKeyboard();

        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        ViewModel.Citations.CollectionChanged += OnCitationsChanged;

        Activated += OnActivated;
        Closed += OnClosed;
    }

    // ---------------------------------------------------------------------
    // Window setup
    // ---------------------------------------------------------------------

    /// <summary>
    /// Frameless, borderless, always-on-top, non-resizable. Extends content into
    /// the (hidden) title bar so the whole surface is ours.
    /// </summary>
    private void ConfigureWindowChrome()
    {
        _appWindow = AppWindow;
        ExtendsContentIntoTitleBar = true;

        if (_appWindow.Presenter is OverlappedPresenter p)
        {
            _presenter = p;
            p.IsMaximizable = false;
            p.IsMinimizable = false;
            p.IsResizable = false;
            p.IsAlwaysOnTop = true;
            p.SetBorderAndTitleBar(false, false);
        }

        // Transparent so the Acrylic backdrop is the only visible material.
        if (_appWindow.TitleBar is not null)
        {
            _appWindow.TitleBar.ExtendsContentIntoTitleBar = true;
        }
    }

    /// <summary>
    /// Apply the SDK 1.6 <see cref="DesktopAcrylicBackdrop"/> by assigning
    /// <see cref="Window.SystemBackdrop"/> (the supported high-level path — the
    /// framework owns the <c>DesktopAcrylicController</c> wiring internally).
    /// Wrapped in try/catch so the window still functions if Acrylic is
    /// unavailable; the translucent XAML brushes provide a usable fallback look.
    /// </summary>
    private void ApplyBackdrop()
    {
        try
        {
            SystemBackdrop = new DesktopAcrylicBackdrop();
        }
        catch
        {
            // No system backdrop: translucent brushes still render a usable surface.
        }
    }

    private void WireKeyboard()
    {
        RootGrid.KeyDown += OnRootKeyDown;
        QueryBox.KeyDown += OnQueryKeyDown;
        _hotkey.HotkeyPressed += (_, _) => _dispatcher.TryEnqueue(Summon);
    }

    /// <summary>
    /// Activate hidden at startup (the window exists but is not shown until the
    /// hotkey summons it) and register the global hotkey against our HWND.
    /// </summary>
    public void InitializeHidden()
    {
        // Activating then hiding gives us a valid HWND for hotkey registration
        // without flashing the window (we immediately hide it).
        IntPtr hwnd = WindowNative.GetWindowHandle(this);

        // Size now so the first summon is correctly centered.
        ResizeToContent();

        _appWindow.Hide();

        bool ok = _hotkey.Register(hwnd, _settings.Hotkey);
        if (!ok)
        {
            // Fall back to the default gesture if a custom one was rejected.
            _hotkey.Register(hwnd, SettingsModel.DefaultHotkey);
        }
    }

    // ---------------------------------------------------------------------
    // Summon / dismiss
    // ---------------------------------------------------------------------

    /// <summary>Show, center on the cursor's monitor, focus the box, play the summon animation.</summary>
    public void Summon()
    {
        ResizeToContent();
        CenterOnCursorMonitor();

        _appWindow.Show();
        Activate();

        // Reset query to a clean slate each summon (Spotlight-style).
        QueryBox.Text = string.Empty;
        ViewModel.OnQueryChanged(string.Empty);

        QueryBox.Focus(FocusState.Programmatic);

        PlaySummonAnimation();
    }

    /// <summary>Play the dismiss animation then hide the window.</summary>
    public void Dismiss()
    {
        try
        {
            var root = ContentRoot;
            var visual = ElementCompositionPreview.GetElementVisual(root);
            var compositor = visual.Compositor;

            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(1f, 0f);
            fade.Duration = TimeSpan.FromMilliseconds(150);

            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            visual.StartAnimation("Opacity", fade);
            batch.Completed += (_, _) => _dispatcher.TryEnqueue(() => _appWindow.Hide());
            batch.End();
        }
        catch
        {
            // If Composition fails, hide immediately — the UI must still work.
            _appWindow.Hide();
        }
    }

    private void PlaySummonAnimation()
    {
        try
        {
            var root = ContentRoot;
            var rootVisual = ElementCompositionPreview.GetElementVisual(root);
            var compositor = rootVisual.Compositor;

            // Root opacity 0 -> 1.
            rootVisual.Opacity = 0f;
            var opacity = compositor.CreateScalarKeyFrameAnimation();
            opacity.InsertKeyFrame(1f, 1f);
            opacity.Duration = TimeSpan.FromMilliseconds(220);
            rootVisual.StartAnimation("Opacity", opacity);

            // Search bar spring scale 0.96 -> 1.0 about its center.
            var barVisual = ElementCompositionPreview.GetElementVisual(SearchBarHost);
            barVisual.CenterPoint = new Vector3(
                (float)(SearchBarHost.ActualWidth / 2),
                (float)(SearchBarHost.ActualHeight / 2),
                0f);
            barVisual.Scale = new Vector3(0.96f, 0.96f, 1f);

            var spring = compositor.CreateSpringVector3Animation();
            spring.FinalValue = Vector3.One;
            spring.DampingRatio = 0.6f;
            spring.Period = TimeSpan.FromMilliseconds(45);
            barVisual.StartAnimation("Scale", spring);

            // Results panel translateY + opacity expand.
            var panelVisual = ElementCompositionPreview.GetElementVisual(ResultsHost);
            panelVisual.Opacity = 0f;
            panelVisual.Offset = new Vector3(0f, -8f, 0f);

            var panelFade = compositor.CreateScalarKeyFrameAnimation();
            panelFade.InsertKeyFrame(1f, 1f);
            panelFade.Duration = TimeSpan.FromMilliseconds(250);
            panelVisual.StartAnimation("Opacity", panelFade);

            var slide = compositor.CreateVector3KeyFrameAnimation();
            slide.InsertKeyFrame(1f, Vector3.Zero);
            slide.Duration = TimeSpan.FromMilliseconds(250);
            panelVisual.StartAnimation("Offset", slide);
        }
        catch
        {
            // Composition unavailable: ensure the content is at least visible.
            ContentRoot.Opacity = 1;
        }
    }

    // ---------------------------------------------------------------------
    // Sizing / centering
    // ---------------------------------------------------------------------

    private void ResizeToContent()
    {
        double scale = GetScaleFactor();
        int widthPx = (int)(WindowWidthDip * scale);
        // Generous height; content is top-aligned and panels are bounded.
        int heightPx = (int)(560 * scale);
        _appWindow.Resize(new SizeInt32(widthPx, heightPx));
    }

    private void CenterOnCursorMonitor()
    {
        // Find the display nearest the current pointer, center within its work area.
        DisplayArea area = DisplayArea.GetFromPoint(GetCursorPoint(), DisplayAreaFallback.Primary);
        RectInt32 work = area.WorkArea;

        int w = _appWindow.Size.Width;
        int h = _appWindow.Size.Height;
        int x = work.X + (work.Width - w) / 2;
        // Slightly above vertical center, Spotlight-style.
        int y = work.Y + (int)((work.Height - h) * 0.30);

        _appWindow.Move(new PointInt32(x, y));
    }

    private PointInt32 GetCursorPoint()
    {
        // Win32 GetCursorPos returns the cursor position in physical screen
        // pixels — exactly what DisplayArea.GetFromPoint expects.
        if (NativeMethods.GetCursorPos(out NativeMethods.POINT pt))
        {
            return new PointInt32(pt.X, pt.Y);
        }
        return new PointInt32(0, 0);
    }

    private double GetScaleFactor()
    {
        try
        {
            // The XAML root's rasterization scale is the DPI scale of the monitor
            // the window currently occupies.
            if (Content is FrameworkElement fe && fe.XamlRoot is not null && fe.XamlRoot.RasterizationScale > 0)
            {
                return fe.XamlRoot.RasterizationScale;
            }
            return 1.0;
        }
        catch
        {
            return 1.0;
        }
    }

    // ---------------------------------------------------------------------
    // Query debounce
    // ---------------------------------------------------------------------

    private void OnQueryTextChanged(object sender, TextChangedEventArgs e)
    {
        // Restart the debounce window on each keystroke.
        _debounceTimer.Stop();
        _debounceTimer.Start();
    }

    // ---------------------------------------------------------------------
    // Keyboard
    // ---------------------------------------------------------------------

    private void OnQueryKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Enter:
                if (IsShiftDown())
                {
                    ViewModel.ExecuteAskAi();
                }
                else
                {
                    ViewModel.ExecuteDefault();
                }
                e.Handled = true;
                break;

            case VirtualKey.Up:
                ViewModel.MoveSelection(-1);
                e.Handled = true;
                break;

            case VirtualKey.Down:
                ViewModel.MoveSelection(+1);
                e.Handled = true;
                break;

            case VirtualKey.Escape:
                Dismiss();
                e.Handled = true;
                break;
        }
    }

    private void OnRootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            Dismiss();
            e.Handled = true;
        }
    }

    private static bool IsShiftDown()
    {
        var state = Microsoft.UI.Input.InputKeyboardSource
            .GetKeyStateForCurrentThread(VirtualKey.Shift);
        return state.HasFlag(CoreVirtualKeyStates.Down);
    }

    // ---------------------------------------------------------------------
    // Blur / activation
    // ---------------------------------------------------------------------

    private void OnActivated(object sender, WindowActivatedEventArgs e)
    {
        // Hide on blur (deactivation), unless a modal settings dialog is open.
        if (e.WindowActivationState == WindowActivationState.Deactivated && !_settingsDialogOpen)
        {
            Dismiss();
        }
    }

    private void OnClosed(object sender, WindowEventArgs e)
    {
        try
        {
            _hotkey.Unregister();
            _hotkey.Dispose();
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    // ---------------------------------------------------------------------
    // Result interaction
    // ---------------------------------------------------------------------

    private void OnResultItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is ResultRow row)
        {
            if (row.IsAskAi || row.App is null)
            {
                ViewModel.ExecuteAskAi();
            }
            else
            {
                ViewModel.Launch(row.App);
            }
        }
    }

    /// <summary>Lazily resolve and assign the per-row app icon when its Image loads.</summary>
    private async void OnRowIconLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Image image)
        {
            return;
        }

        if (image.DataContext is not ResultRow row || row.App is null)
        {
            image.Source = null;
            return;
        }

        var bitmap = await IconLoader.GetIconAsync(row.App);
        if (bitmap is not null)
        {
            image.Source = bitmap;
        }
    }

    private void OnCitationClick(object sender, RoutedEventArgs e)
    {
        if (sender is HyperlinkButton button && button.Tag is string url && !string.IsNullOrWhiteSpace(url))
        {
            ViewModel.OpenUrl(url);
        }
    }

    private void OnRetryClick(object sender, RoutedEventArgs e) => ViewModel.RetryAsk();

    // ---------------------------------------------------------------------
    // Settings
    // ---------------------------------------------------------------------

    private async void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        _settingsDialogOpen = true;
        try
        {
            var dialog = new SettingsFlyout(_settings.Clone())
            {
                XamlRoot = Content.XamlRoot,
            };

            ContentDialogResult result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary && dialog.Result is { } updated)
            {
                _settingsStore.Save(updated);
                _settings = updated;
                _aiConfig.Update(updated);
                ViewModel.IsApiKeyConfigured = updated.IsApiKeyConfigured;

                // Re-register the (possibly changed) hotkey.
                IntPtr hwnd = WindowNative.GetWindowHandle(this);
                _hotkey.Unregister();
                if (!_hotkey.Register(hwnd, updated.Hotkey))
                {
                    _hotkey.Register(hwnd, SettingsModel.DefaultHotkey);
                }
            }
        }
        finally
        {
            _settingsDialogOpen = false;
        }
    }

    // ---------------------------------------------------------------------
    // x:Bind view-state helpers (one-way; updated when ViewModel.State changes)
    // ---------------------------------------------------------------------

    /// <summary>
    /// Drive the mutually-exclusive result panes from VM state. Cross-fades the
    /// panel content on state change. Subscribed once from the ctor.
    /// </summary>
    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.State):
                ApplyState(ViewModel.State);
                break;
            case nameof(MainViewModel.Citations):
                // Collection identity doesn't change; handled by CollectionChanged below.
                break;
        }
    }

    private void OnCitationsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        SourcesPanel.Visibility = ViewModel.Citations.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyState(ViewState state)
    {
        // Apps and Empty both live in the ListView region; Empty also shows a hint.
        ResultsList.Visibility = state is ViewState.Apps ? Visibility.Visible : Visibility.Collapsed;
        EmptyHint.Visibility = state is ViewState.Empty ? Visibility.Visible : Visibility.Collapsed;
        ErrorPane.Visibility = state is ViewState.Error ? Visibility.Visible : Visibility.Collapsed;

        bool answer = state is ViewState.AiAnswer;
        if (answer && AnswerPane.Visibility != Visibility.Visible)
        {
            AnswerPane.Visibility = Visibility.Visible;
            CrossFadeIn(AnswerPane);
        }
        else if (!answer)
        {
            AnswerPane.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>Simple opacity cross-fade for a panel becoming visible.</summary>
    private static void CrossFadeIn(UIElement element)
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var compositor = visual.Compositor;
            visual.Opacity = 0f;
            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(1f, 1f);
            fade.Duration = TimeSpan.FromMilliseconds(180);
            visual.StartAnimation("Opacity", fade);
        }
        catch
        {
            element.Opacity = 1;
        }
    }

    /// <summary>Minimal Win32 interop for the global cursor position.</summary>
    private static class NativeMethods
    {
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        public struct POINT
        {
            public int X;
            public int Y;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        public static extern bool GetCursorPos(out POINT lpPoint);
    }
}
