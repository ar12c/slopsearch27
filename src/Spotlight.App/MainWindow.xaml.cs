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
using Spotlight.App.Composition;
using Spotlight.App.Converters;
using Spotlight.App.ViewModels;
using Spotlight.App.Views;
using Spotlight.Core.Indexing;
using Spotlight.Core.Models;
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
/// The single frameless, transparent, always-on-top overlay launcher window
/// (macOS-Spotlight style). Hidden at rest; summoned by the global hotkey.
/// At rest it shows a narrow floating glass <b>pill</b>; on typing a separate
/// glass <b>drawer</b> blooms out below it (app icon grid or streaming AI
/// answer). Owns the per-surface liquid-glass material, the bloom open/collapse
/// animations, the ~120ms query debounce, keyboard routing, and the
/// summon/dismiss lifecycle.
/// </summary>
public sealed partial class MainWindow : Window
{
    // -- Overlay geometry (DIPs; scaled by the monitor rasterization factor). --
    private const float PillWidth = 440f;
    private const float PillHeight = 56f;
    private const float PillCornerRadius = 28f;
    private const float PillDrawerGap = 6f;
    private const float DrawerWidth = 520f;
    private const float DrawerMaxHeight = 460f;
    private const float DrawerCornerRadius = 24f;

    // Margin reserved around the surfaces for the soft drop shadows so they are
    // not clipped by the (transparent) window bounds.
    private const float ShadowMargin = 40f;

    // Single source of truth for the drawer bloom-open duration. Must match the
    // morph duration in LiquidGlass.AnimateBloomOpen (passed explicitly below);
    // the content/shadow fade-in is delayed to 70% of it so it lands as the
    // surface settles.
    private const double BloomOpenMs = 360;

    public MainViewModel ViewModel { get; }

    private readonly IHotkeyService _hotkey;
    private readonly ISettingsStore _settingsStore;
    private readonly SettingsAiConfig _aiConfig;
    private SettingsModel _settings;

    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _debounceTimer;
    private readonly AppCategoryClassifier _classifier = new();

    private AppWindow _appWindow = null!;
    private OverlappedPresenter? _presenter;
    private bool _settingsDialogOpen;

    // -- Composition glass surfaces (built once on first load). --
    private Compositor? _compositor;
    private ShapeVisual? _pillVisual;
    private ShapeVisual? _drawerVisual;
    private CompositionRoundedRectangleGeometry? _drawerGeometry;
    // Soft drop-shadow host for the drawer (spec §4 part 3). Sized/positioned to
    // the *expanded* drawer and faded in/out with the content (not morphed with
    // the bloom) — see OpenDrawer/CollapseDrawer.
    private SpriteVisual? _drawerShadowHost;
    private bool _glassBuilt;
    private bool _drawerOpen;

    // Currently selected category tab ("All" means no filter). Reset each summon.
    private string _selectedCategory = AllCategory;
    private const string AllCategory = "All";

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
        WireKeyboard();
        BuildCategoryTabs();

        // Build the glass surfaces once the visual tree (and its Compositor) is ready.
        RootGrid.Loaded += OnRootLoaded;

        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        ViewModel.ResultRows.CollectionChanged += OnResultRowsChanged;
        ViewModel.Citations.CollectionChanged += OnCitationsChanged;

        Activated += OnActivated;
        Closed += OnClosed;
    }

    // ---------------------------------------------------------------------
    // Window setup
    // ---------------------------------------------------------------------

    /// <summary>
    /// Frameless, borderless, always-on-top, non-resizable, and absent from the
    /// taskbar / Alt-Tab switchers. Extends content into the (hidden) title bar
    /// so the whole surface is ours.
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

        if (_appWindow.TitleBar is not null)
        {
            _appWindow.TitleBar.ExtendsContentIntoTitleBar = true;
        }

        // §7 fallback + "not in switchers": enable per-pixel layered alpha and
        // the tool-window extended style on the HWND. The layered style lets the
        // empty window area render transparent on runtimes where the composition
        // root would otherwise paint opaque; the tool-window style keeps the
        // overlay out of the taskbar and Alt-Tab switcher (this SDK's
        // OverlappedPresenter has no IsShownInSwitchers). Non-fatal if it fails.
        EnableTransparentSurface();
    }

    /// <summary>
    /// §7 transparency fallback. The primary approach is a transparent
    /// composition root (no <see cref="Window.SystemBackdrop"/>) with the
    /// pill/drawer painted as composition glass visuals. On runtimes where the
    /// empty window area still renders opaque, the layered-window extended style
    /// lets per-pixel alpha through.
    /// </summary>
    /// <remarks>
    /// Wrapped so any interop failure is non-fatal — the overlay still functions
    /// without it. TRUE transparency must be verified visually at runtime; the
    /// worst-case documented fallback is a single near-invisible full-window
    /// acrylic (not enabled here to keep the surfaces as the only material).
    /// </remarks>
    private void EnableTransparentSurface()
    {
        try
        {
            IntPtr hwnd = WindowNative.GetWindowHandle(this);
            IntPtr exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE);
            long updatedBits = exStyle.ToInt64()
                | NativeMethods.WS_EX_LAYERED      // per-pixel alpha (transparency)
                | NativeMethods.WS_EX_TOOLWINDOW;  // hide from taskbar + Alt-Tab
            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, (IntPtr)updatedBits);
        }
        catch
        {
            // Non-fatal: composition-root transparency is the primary path.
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
    // Composition glass surfaces
    // ---------------------------------------------------------------------

    /// <summary>
    /// Build the pill and drawer liquid-glass surfaces once the XAML tree (and
    /// its Compositor) is available. The pill surface is static; the drawer
    /// surface is seeded collapsed and morphed by the bloom animations.
    /// </summary>
    private void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        BuildGlassSurfaces();
        // Reflect the current VM state now that the surfaces exist.
        ApplyState(ViewModel.State);
    }

    private void BuildGlassSurfaces()
    {
        if (_glassBuilt)
        {
            return;
        }

        try
        {
            _compositor = ElementCompositionPreview.GetElementVisual(RootGrid).Compositor;

            // Each surface is mounted inside a ContainerVisual that stacks a
            // SpriteVisual *shadow host* (bottom) under the glass ShapeVisual
            // (top). The shadow host carries LiquidGlass.CreateGlassShadow with a
            // rounded-rect mask so the soft drop shadow matches the surface
            // corners (spec §4 part 3 — the "disconnected floating surfaces"
            // look). DropShadow can't attach to a ShapeVisual directly, hence the
            // dedicated SpriteVisual host. ShadowMargin reserves room so the cast
            // shadow isn't clipped by the (transparent) window bounds.

            // -- Pill: static rounded glass surface + always-on shadow. --
            var (pillVisual, _) = LiquidGlass.CreateGlassSurface(
                _compositor,
                new Vector2(PillWidth, PillHeight),
                PillCornerRadius);
            _pillVisual = pillVisual;

            var pillContainer = _compositor.CreateContainerVisual();
            pillContainer.Size = new Vector2(PillWidth, PillHeight);
            var pillShadowHost = CreateShadowHost(
                _compositor, new Vector2(PillWidth, PillHeight), PillCornerRadius);
            pillContainer.Children.InsertAtBottom(pillShadowHost); // shadow behind glass
            pillContainer.Children.InsertAtTop(pillVisual);
            ElementCompositionPreview.SetElementChildVisual(PillGlassHost, pillContainer);

            // -- Drawer: glass surface that blooms. Built at expanded size, then
            //    seeded collapsed by AnimateBloom* on open/close. The shadow host
            //    is sized to the *expanded* drawer (r24) and faded in/out with the
            //    content rather than morphed through the bloom (see OpenDrawer). --
            var (drawerVisual, drawerGeometry) = LiquidGlass.CreateGlassSurface(
                _compositor,
                new Vector2(DrawerWidth, DrawerMaxHeight),
                DrawerCornerRadius);
            _drawerVisual = drawerVisual;
            _drawerGeometry = drawerGeometry;

            var drawerContainer = _compositor.CreateContainerVisual();
            drawerContainer.Size = new Vector2(DrawerWidth, DrawerMaxHeight);
            _drawerShadowHost = CreateShadowHost(
                _compositor, new Vector2(DrawerWidth, DrawerMaxHeight), DrawerCornerRadius);
            // Hidden until the drawer settles open (faded with DrawerContent).
            _drawerShadowHost.Opacity = 0f;
            drawerContainer.Children.InsertAtBottom(_drawerShadowHost); // shadow behind glass
            drawerContainer.Children.InsertAtTop(drawerVisual);
            ElementCompositionPreview.SetElementChildVisual(DrawerGlassHost, drawerContainer);

            _glassBuilt = true;
        }
        catch
        {
            // Composition unavailable: the XAML content layer still renders the
            // borders/rims so the UI remains usable (verify visually).
            _glassBuilt = false;
        }
    }

    /// <summary>
    /// Builds a <see cref="SpriteVisual"/> that casts a soft, rounded-corner drop
    /// shadow matching a glass surface of <paramref name="size"/> /
    /// <paramref name="cornerRadius"/>. The shadow silhouette is masked to the
    /// rounded rect via a <see cref="CompositionVisualSurface"/> rendered from an
    /// opaque rounded-rect shape, so the cast is rounded rather than a hard
    /// rectangle. Insert this BELOW the glass <see cref="ShapeVisual"/> so the
    /// shadow sits behind it.
    /// </summary>
    private static SpriteVisual CreateShadowHost(
        Compositor compositor, Vector2 size, float cornerRadius)
    {
        // Opaque rounded-rect shape used purely as the shadow's silhouette source.
        var maskGeometry = compositor.CreateRoundedRectangleGeometry();
        maskGeometry.Size = size;
        maskGeometry.CornerRadius = new Vector2(cornerRadius, cornerRadius);

        var maskShape = compositor.CreateSpriteShape(maskGeometry);
        maskShape.FillBrush = compositor.CreateColorBrush(Microsoft.UI.Colors.White);

        var maskShapeVisual = compositor.CreateShapeVisual();
        maskShapeVisual.Size = size;
        maskShapeVisual.Shapes.Add(maskShape);

        // Render the opaque rounded rect to a surface and use its alpha as the
        // DropShadow mask, giving the shadow rounded corners.
        var visualSurface = compositor.CreateVisualSurface();
        visualSurface.SourceVisual = maskShapeVisual;
        visualSurface.SourceSize = size;
        var maskBrush = compositor.CreateSurfaceBrush(visualSurface);

        var shadow = LiquidGlass.CreateGlassShadow(compositor);
        shadow.Mask = maskBrush;

        var host = compositor.CreateSpriteVisual();
        host.Size = size;
        host.Shadow = shadow;
        return host;
    }

    // ---------------------------------------------------------------------
    // Summon / dismiss
    // ---------------------------------------------------------------------

    /// <summary>Show, center on the cursor's monitor, focus the box, reset state.</summary>
    public void Summon()
    {
        ResizeToContent();
        CenterOnCursorMonitor();

        _appWindow.Show();
        Activate();

        // Reset query to a clean slate each summon (Spotlight-style).
        QueryBox.Text = string.Empty;
        ViewModel.OnQueryChanged(string.Empty);

        // "All" tab is reselected on every summon.
        SelectCategory(AllCategory);

        QueryBox.Focus(FocusState.Programmatic);

        PlaySummonAnimation();
    }

    /// <summary>Play the dismiss animation then hide the window.</summary>
    public void Dismiss()
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(RootGrid);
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

    /// <summary>
    /// Fade + spring the pill in on summon. The drawer is driven separately by
    /// the bloom animations off the VM state.
    /// </summary>
    private void PlaySummonAnimation()
    {
        try
        {
            var rootVisual = ElementCompositionPreview.GetElementVisual(RootGrid);
            var compositor = rootVisual.Compositor;

            // Root opacity 0 -> 1 (resets any leftover dismiss fade).
            rootVisual.Opacity = 0f;
            var opacity = compositor.CreateScalarKeyFrameAnimation();
            opacity.InsertKeyFrame(1f, 1f);
            opacity.Duration = TimeSpan.FromMilliseconds(200);
            rootVisual.StartAnimation("Opacity", opacity);

            // Pill spring scale 0.96 -> 1.0 about its center.
            var pillVisual = ElementCompositionPreview.GetElementVisual(PillRoot);
            pillVisual.CenterPoint = new Vector3(
                (float)(PillRoot.ActualWidth / 2),
                (float)(PillRoot.ActualHeight / 2),
                0f);
            pillVisual.Scale = new Vector3(0.96f, 0.96f, 1f);

            var spring = compositor.CreateSpringVector3Animation();
            spring.FinalValue = Vector3.One;
            spring.DampingRatio = 0.6f;
            spring.Period = TimeSpan.FromMilliseconds(45);
            pillVisual.StartAnimation("Scale", spring);
        }
        catch
        {
            // Composition unavailable: ensure the content is at least visible.
            RootGrid.Opacity = 1;
        }
    }

    // ---------------------------------------------------------------------
    // Bloom (drawer open / collapse) + content motion
    // ---------------------------------------------------------------------

    /// <summary>
    /// Bloom the drawer open to the given content height and fade/slide its
    /// content in starting at ~70% of the morph so it lands as the drawer
    /// settles (spec §5 content motion).
    /// </summary>
    private void OpenDrawer()
    {
        if (!_glassBuilt || _drawerVisual is null || _drawerGeometry is null)
        {
            // No composition: just show the content layer directly.
            DrawerRoot.Visibility = Visibility.Visible;
            DrawerContent.Opacity = 1;
            _drawerOpen = true;
            return;
        }

        DrawerRoot.Visibility = Visibility.Visible;

        var expandedSize = new Vector2(DrawerWidth, DrawerMaxHeight);
        // The drawer surface is positioned at the host's origin (the host Grid is
        // already laid out under the pill with the 6px gap), so it blooms in place.
        LiquidGlass.AnimateBloomOpen(
            _drawerVisual,
            _drawerGeometry,
            expandedSize,
            expandedOffset: Vector3.Zero,
            expandedCornerRadius: DrawerCornerRadius,
            collapsedOffset: new Vector3((DrawerWidth - 18f) / 2f, 0f, 0f),
            duration: TimeSpan.FromMilliseconds(BloomOpenMs));

        AnimateDrawerContentIn();
        _drawerOpen = true;
    }

    /// <summary>Collapse the drawer to the 18px seed circle; hide content first.</summary>
    private void CollapseDrawer()
    {
        if (!_drawerOpen)
        {
            DrawerRoot.Visibility = Visibility.Collapsed;
            return;
        }

        // Content disappears immediately so the morph isn't fighting it.
        DrawerContent.Opacity = 0;
        // The drop shadow fades out first too (it belongs to the resting drawer,
        // not the collapsing seed circle).
        if (_drawerShadowHost is not null)
        {
            _drawerShadowHost.Opacity = 0f;
        }

        if (!_glassBuilt || _drawerVisual is null || _drawerGeometry is null)
        {
            DrawerRoot.Visibility = Visibility.Collapsed;
            _drawerOpen = false;
            return;
        }

        try
        {
            var compositor = _drawerVisual.Compositor;
            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            LiquidGlass.AnimateBloomCollapse(
                _drawerVisual,
                _drawerGeometry,
                collapsedOffset: new Vector3((DrawerWidth - 18f) / 2f, 0f, 0f));
            batch.Completed += (_, _) => _dispatcher.TryEnqueue(() =>
            {
                // Only hide if we didn't re-open in the meantime.
                if (!_drawerOpen)
                {
                    DrawerRoot.Visibility = Visibility.Collapsed;
                }
            });
            batch.End();
        }
        catch
        {
            DrawerRoot.Visibility = Visibility.Collapsed;
        }

        _drawerOpen = false;
    }

    /// <summary>
    /// Fade in (+slide up ~4px) the drawer's XAML content, delayed to ~70% of the
    /// ~360ms bloom so it lands as the surface settles.
    /// </summary>
    private void AnimateDrawerContentIn()
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(DrawerContent);
            var compositor = visual.Compositor;
            var delay = TimeSpan.FromMilliseconds(BloomOpenMs * 0.7);

            DrawerContent.Opacity = 0;
            visual.Offset = new Vector3(0f, 4f, 0f);

            var fade = compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(1f, 1f);
            fade.Duration = TimeSpan.FromMilliseconds(160);
            fade.DelayTime = delay;
            fade.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;

            var slide = compositor.CreateVector3KeyFrameAnimation();
            slide.InsertKeyFrame(1f, Vector3.Zero);
            slide.Duration = TimeSpan.FromMilliseconds(160);
            slide.DelayTime = delay;
            slide.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;

            // Keep the XAML Opacity in sync (composition opacity on a XAML host
            // element is honoured, but set the property too for the no-comp path).
            DrawerContent.Opacity = 1;
            visual.StartAnimation("Opacity", fade);
            visual.StartAnimation("Offset", slide);

            // Fade the drop shadow in on the same delayed schedule so it appears
            // as the drawer settles open (and is already faded out on collapse).
            if (_drawerShadowHost is not null)
            {
                var shadowFade = compositor.CreateScalarKeyFrameAnimation();
                shadowFade.InsertKeyFrame(1f, 1f);
                shadowFade.Duration = TimeSpan.FromMilliseconds(160);
                shadowFade.DelayTime = delay;
                shadowFade.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
                _drawerShadowHost.StartAnimation("Opacity", shadowFade);
            }
        }
        catch
        {
            DrawerContent.Opacity = 1;
        }
    }

    // ---------------------------------------------------------------------
    // Sizing / centering
    // ---------------------------------------------------------------------

    /// <summary>
    /// Size the window to hold the pill + gap + max drawer (+ shadow margins),
    /// scaled by the monitor DPI factor.
    /// </summary>
    private void ResizeToContent()
    {
        double scale = GetScaleFactor();

        // Width: the wider drawer + shadow on both sides.
        double widthDip = DrawerWidth + ShadowMargin * 2;
        // Height: pill + gap + max drawer + shadow top/bottom.
        double heightDip = PillHeight + PillDrawerGap + DrawerMaxHeight + ShadowMargin * 2;

        int widthPx = (int)(widthDip * scale);
        int heightPx = (int)(heightDip * scale);
        _appWindow.Resize(new SizeInt32(widthPx, heightPx));
    }

    private void CenterOnCursorMonitor()
    {
        // Find the display nearest the current pointer, center horizontally and
        // anchor ~28% down the work area (Spotlight-style).
        DisplayArea area = DisplayArea.GetFromPoint(GetCursorPoint(), DisplayAreaFallback.Primary);
        RectInt32 work = area.WorkArea;

        int w = _appWindow.Size.Width;
        int h = _appWindow.Size.Height;
        int x = work.X + (work.Width - w) / 2;
        int y = work.Y + (int)(work.Height * 0.28);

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
                MoveSelectionToVisible(-1);
                e.Handled = true;
                break;

            case VirtualKey.Down:
                MoveSelectionToVisible(+1);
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

    /// <summary>Lazily resolve and assign the per-cell app icon when its Image loads.</summary>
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
    // Category tabs (view-layer filtering; VM contract untouched)
    // ---------------------------------------------------------------------

    /// <summary>
    /// Build the tab row once: "All" plus the classifier's ordered categories.
    /// Each tab is a Button whose Tag carries the category name.
    /// </summary>
    private void BuildCategoryTabs()
    {
        CategoryTabs.Children.Clear();

        AddCategoryTab(AllCategory);
        foreach (var category in _classifier.Categories)
        {
            AddCategoryTab(category);
        }
    }

    private void AddCategoryTab(string category)
    {
        var button = new Button
        {
            Content = category,
            Tag = category,
            Style = Application.Current.Resources["CategoryTabStyle"] as Style,
        };
        button.Click += OnCategoryTabClick;
        CategoryTabs.Children.Add(button);
    }

    private void OnCategoryTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string category })
        {
            SelectCategory(category);
        }
    }

    /// <summary>
    /// Set the active category, restyle the tab row, and re-filter the visible
    /// grid cells. The pinned Ask-AI cell is always visible regardless of tab.
    /// </summary>
    private void SelectCategory(string category)
    {
        _selectedCategory = category;

        foreach (var child in CategoryTabs.Children)
        {
            if (child is Button button)
            {
                bool active = (button.Tag as string) == category;
                button.Background = active
                    ? (Brush)Application.Current.Resources["TabActiveBrush"]
                    : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                button.Foreground = active
                    ? (Brush)Application.Current.Resources["GlassTextBrush"]
                    : (Brush)Application.Current.Resources["GlassSubtleTextBrush"];
            }
        }

        ApplyCategoryFilter();

        // After (re)filtering, the previously selected cell may now be hidden.
        // Snap the bound selection onto the first visible row so the highlight —
        // and Enter/ExecuteDefault — never act on a filtered-out cell.
        SnapSelectionToFirstVisible();
    }

    /// <summary>
    /// Show/hide grid cells by category without mutating the VM's ResultRows.
    /// Apps whose Classify is null appear only under "All"; the Ask-AI cell is
    /// always shown.
    /// </summary>
    private void ApplyCategoryFilter()
    {
        for (int i = 0; i < ViewModel.ResultRows.Count; i++)
        {
            if (AppsGrid.ContainerFromIndex(i) is not GridViewItem container)
            {
                continue;
            }

            var row = ViewModel.ResultRows[i];
            container.Visibility = IsRowVisibleInCategory(row)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    private bool IsRowVisibleInCategory(ResultRow row)
    {
        // The pinned Ask-AI affordance is always visible.
        if (row.IsAskAi || row.App is null)
        {
            return true;
        }

        if (_selectedCategory == AllCategory)
        {
            return true;
        }

        return _classifier.Classify(row.App) == _selectedCategory;
    }

    /// <summary>
    /// View-layer check: is the <see cref="ResultRow"/> at <paramref name="index"/>
    /// visible under the current category? Used to keep keyboard selection (and
    /// therefore Enter/ExecuteDefault) on a cell that's actually shown.
    /// </summary>
    private bool IsIndexVisibleInCategory(int index)
    {
        if (index < 0 || index >= ViewModel.ResultRows.Count)
        {
            return false;
        }

        return IsRowVisibleInCategory(ViewModel.ResultRows[index]);
    }

    /// <summary>
    /// Step <see cref="MainViewModel.SelectedIndex"/> by <paramref name="direction"/>
    /// (±1) to the next row that's <i>visible</i> under the active category,
    /// skipping cells hidden by the filter. Clamped at the ends: if there is no
    /// visible row further in that direction, the selection stays put. Keeps
    /// SelectedIndex (the bound source of truth) on a visible cell.
    /// </summary>
    private void MoveSelectionToVisible(int direction)
    {
        int count = ViewModel.ResultRows.Count;
        if (count == 0)
        {
            ViewModel.SelectedIndex = -1;
            return;
        }

        // From no selection, an arrow key lands on the first visible row.
        if (ViewModel.SelectedIndex < 0)
        {
            int first = FirstVisibleIndex();
            if (first >= 0)
            {
                ViewModel.SelectedIndex = first;
            }
            return;
        }

        for (int i = ViewModel.SelectedIndex + direction; i >= 0 && i < count; i += direction)
        {
            if (IsIndexVisibleInCategory(i))
            {
                ViewModel.SelectedIndex = i;
                return;
            }
        }
        // No visible row in that direction: leave the selection where it is.
    }

    /// <summary>First visible row index under the active category, or -1 if none.</summary>
    private int FirstVisibleIndex()
    {
        for (int i = 0; i < ViewModel.ResultRows.Count; i++)
        {
            if (IsIndexVisibleInCategory(i))
            {
                return i;
            }
        }
        return -1;
    }

    /// <summary>
    /// Snap <see cref="MainViewModel.SelectedIndex"/> onto the first visible row
    /// under the active category so the highlight (and Enter) is never left on a
    /// cell hidden by the filter. Falls to -1 only if nothing is visible (the
    /// pinned Ask-AI row is always visible, so this normally lands on a real row).
    /// </summary>
    private void SnapSelectionToFirstVisible()
    {
        if (ViewModel.SelectedIndex >= 0 && IsIndexVisibleInCategory(ViewModel.SelectedIndex))
        {
            // Current selection is already visible — keep it.
            return;
        }

        ViewModel.SelectedIndex = FirstVisibleIndex();
    }

    // ---------------------------------------------------------------------
    // View-state wiring (driven by ViewModel.State via PropertyChanged)
    // ---------------------------------------------------------------------

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.State))
        {
            ApplyState(ViewModel.State);
        }
    }

    private void OnResultRowsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        // Re-apply the category filter as containers are (re)materialized after a
        // query change. Deferred so the GridView has generated its containers.
        // Then snap the selection onto a visible row so the highlight (and Enter)
        // isn't left on a cell hidden by a non-"All" tab.
        _dispatcher.TryEnqueue(() =>
        {
            ApplyCategoryFilter();
            SnapSelectionToFirstVisible();
        });
    }

    private void OnCitationsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        SourcesPanel.Visibility = ViewModel.Citations.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Drive the drawer (bloom open/collapse) and its mutually-exclusive content
    /// panes from the VM state. Empty -> drawer collapsed (pill only); the other
    /// states bloom the drawer open with their pane.
    /// </summary>
    private void ApplyState(ViewState state)
    {
        // Pick the active content pane.
        AppsPane.Visibility = state is ViewState.Apps ? Visibility.Visible : Visibility.Collapsed;
        AnswerPane.Visibility = state is ViewState.AiAnswer ? Visibility.Visible : Visibility.Collapsed;
        ErrorPane.Visibility = state is ViewState.Error ? Visibility.Visible : Visibility.Collapsed;

        if (state is ViewState.Empty)
        {
            CollapseDrawer();
            return;
        }

        // Apps / AiAnswer / Error all open the drawer.
        if (!_drawerOpen)
        {
            OpenDrawer();
        }
        else
        {
            // Already open (state switch, e.g. Apps -> AiAnswer): keep content visible.
            DrawerContent.Opacity = 1;
        }

        if (state is ViewState.Apps)
        {
            ApplyCategoryFilter();
        }
    }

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
    // Win32 interop
    // ---------------------------------------------------------------------

    /// <summary>
    /// Minimal Win32 interop: global cursor position (centering) and the layered
    /// extended-window-style toggle (§7 transparency fallback).
    /// </summary>
    private static class NativeMethods
    {
        public const int GWL_EXSTYLE = -20;
        public const long WS_EX_LAYERED = 0x80000;
        public const long WS_EX_TOOLWINDOW = 0x80;

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        public struct POINT
        {
            public int X;
            public int Y;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        public static extern bool GetCursorPos(out POINT lpPoint);

        // 64-bit GetWindowLongPtr/SetWindowLongPtr (the app targets win-x64).
        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        public static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    }
}
