using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using EveCommandCenter.Models;
using EveCommandCenter.Services;

namespace EveCommandCenter.Views;

public partial class MiningFleetOverviewWindow : Window
{
    public static readonly DependencyProperty CardOrientationProperty = DependencyProperty.Register(
        nameof(CardOrientation), typeof(System.Windows.Controls.Orientation), typeof(MiningFleetOverviewWindow),
        new PropertyMetadata(System.Windows.Controls.Orientation.Horizontal));
    public System.Windows.Controls.Orientation CardOrientation
    {
        get => (System.Windows.Controls.Orientation)GetValue(CardOrientationProperty);
        set => SetValue(CardOrientationProperty, value);
    }
    private Window? _controlTile;
    private bool _tileClosing;
    private bool _overviewHidden;
    // One owner renders the cards; the actual XAML toolbar moves into a second,
    // independently positioned window. No duplicated buttons, event handlers or ESI.
    internal void SetOverviewHidden(bool hidden)
    {
        _overviewHidden = hidden;
        if(hidden) { Hide(); _controlTile?.Hide(); }
        else ShowControlTile();
    }
    internal void ShowControlTile()
    {
        _overviewHidden = false;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        EnsureSeparateControlWindow();
        if (_controlTile?.WindowState == WindowState.Minimized)
            _controlTile.WindowState = WindowState.Normal;
        _controlTile?.Show();
        _controlTile?.Activate();
        ApplyOrientation();
        ApplyCombinedMode();
        RefreshCards();
        MaintainControlTile();
    }

    // The bar is an independent HWND. A newly foregrounded/topmost EVE client
    // can cover it without changing WPF's Topmost property or IsVisible flag.
    // Restore its native order without activating it or interrupting EVE input.
    internal void MaintainControlTile(IntPtr? foreground = null)
    {
        if (_overviewHidden || _tileClosing || !IsVisible || WindowState == WindowState.Minimized || _controlTile == null) return;
        var toolbar = _controlTile;
        if (toolbar.WindowState == WindowState.Minimized) toolbar.WindowState = WindowState.Normal;
        if (!toolbar.IsVisible) toolbar.Show();
        toolbar.Topmost = Topmost;
        var hwnd = new System.Windows.Interop.WindowInteropHelper(toolbar).Handle;
        if (hwnd == IntPtr.Zero) return;
        if (EveCommandCenter.Interop.User32.GetWindowRect(hwnd, out var rect))
        {
            var work = System.Windows.Forms.Screen.FromHandle(hwnd).WorkingArea;
            double scale = EveCommandCenter.Interop.DpiHelper.GetScaleFactor(toolbar);
            toolbar.MinWidth = Math.Min(650, work.Width / scale);
            toolbar.MaxWidth = work.Width / scale;
            var position = RecoverOverviewPosition(System.Drawing.Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom), work);
            if (position.X != rect.Left || position.Y != rect.Top)
                EveCommandCenter.Interop.User32.SetWindowPos(hwnd, IntPtr.Zero, position.X, position.Y, 0, 0,
                    EveCommandCenter.Interop.User32.SWP_NOSIZE | EveCommandCenter.Interop.User32.SWP_NOZORDER | EveCommandCenter.Interop.User32.SWP_NOACTIVATE);
        }
        var active = foreground ?? EveCommandCenter.Interop.User32.GetForegroundWindow();
        if (Topmost && MinerItems.Items.OfType<FleetCard>().Any(c => c.SourceHwnd != IntPtr.Zero && c.SourceHwnd == active))
            EveCommandCenter.Interop.User32.SetWindowPos(hwnd, EveCommandCenter.Interop.User32.HWND_TOPMOST, 0, 0, 0, 0,
                EveCommandCenter.Interop.User32.SWP_NOMOVE | EveCommandCenter.Interop.User32.SWP_NOSIZE | EveCommandCenter.Interop.User32.SWP_NOACTIVATE);
    }

    // The Alt gesture is intercepted on the control Window before child buttons,
    // matching the existing preview wall behaviour without sacrificing clicks.
    internal static bool IsControlStripDragGesture(ModifierKeys modifiers, MouseButtonState button)
        => (modifiers & ModifierKeys.Alt) != 0 && button == MouseButtonState.Pressed;

    private void EnsureSeparateControlWindow()
    {
        if (_controlTile != null || !IsLoaded) return;
        // Both controls and cards already exist in this window's XAML namescope.
        // Reparent the real header to preserve all bindings and Click handlers.
        var border = (System.Windows.Controls.Border)Content;
        var grid = (System.Windows.Controls.Grid)border.Child;
        if (!grid.Children.Contains(OverviewHeader))
            throw new InvalidOperationException("Overview header was already detached without an owner.");
        grid.Children.Remove(OverviewHeader);
        grid.RowDefinitions[0].Height = new GridLength(0);
        VerticalHeader.Visibility = Visibility.Collapsed;
        OverviewHeader.Visibility = Visibility.Visible;
        OverviewHeader.Margin = new Thickness(3, 0, 3, 0);

        var toolbar = new Window {
            Title = "EVE Command Center Control",
            // Leave a little room for the EVE client window frame without wrapping controls.
            Width = Math.Min(2080, Math.Max(820, SystemParameters.WorkArea.Width - 12)),
            MinWidth = 650,
            Height = 40,
            SizeToContent = SizeToContent.Height,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize, // Controls stay automatically sized; Alt+drag moves them.
            AllowsTransparency = true,
            Background = System.Windows.Media.Brushes.Transparent,
            Topmost = Topmost,
            ShowInTaskbar = false,
            ShowActivated = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Resources = Resources,
            Content = new System.Windows.Controls.Border {
                Background = new System.Windows.Media.SolidColorBrush(
                    (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#F20B1416")),
                BorderBrush = new System.Windows.Media.SolidColorBrush(
                    (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#2C6D60")),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(6, 4, 6, 4),
                Child = OverviewHeader
            }
        };
        // The former tiny Command Deck used these preferences too. Don't restore
        // its 260px geometry as if it were this full-width toolbar.
        if (_prefs.ControlTileX.HasValue && _prefs.ControlTileY.HasValue) {
            toolbar.Left = _prefs.ControlTileX.Value;
            toolbar.Top = _prefs.ControlTileY.Value;
        } else {
            double initialLeft = double.IsFinite(Left) ? Left : SystemParameters.WorkArea.Left;
            double initialTop = double.IsFinite(Top) ? Top : SystemParameters.WorkArea.Top + 50;
            toolbar.Left = Math.Max(SystemParameters.VirtualScreenLeft, initialLeft);
            toolbar.Top = Math.Max(SystemParameters.VirtualScreenTop, initialTop - 45);
        }
        _controlTile = toolbar;
        Title = "EVE Command Center Preview Wall";
        toolbar.PreviewMouseLeftButtonDown += (_, e) => {
            if (!IsControlStripDragGesture(Keyboard.Modifiers, e.LeftButton)) return;
            e.Handled = true;
            try { toolbar.DragMove(); }
            catch (InvalidOperationException) { /* Drag ended before WPF began capture. */ }
        };
        toolbar.LocationChanged += (_, _) => SaveControlTile();
        toolbar.Closing += (_, e) => {
            if (_tileClosing) return;
            e.Cancel = true;
            // Close the owning wall, then both windows dispose together.
            Dispatcher.BeginInvoke(new Action(Close));
        };
        toolbar.Show();
        // For an existing wall at the screen top, initially place the cards
        // immediately below the controls. Afterwards both windows move independently.
        if (!double.IsFinite(Top) ||
            (Top < toolbar.Top + toolbar.ActualHeight + 3 &&
             (!double.IsFinite(Left) || Math.Abs(Left - toolbar.Left) < 500))) {
            Top = Math.Min(SystemParameters.WorkArea.Bottom - MinHeight,
                toolbar.Top + toolbar.ActualHeight + 5);
            if (!double.IsFinite(Left)) Left = toolbar.Left;
        }
        ApplyOrientation();
    }

    private void SaveControlTile()
    {
        if (_controlTile == null) return;
        _prefs.ControlTileX = _controlTile.Left; _prefs.ControlTileY = _controlTile.Top;
    }

    private readonly OverviewPortraitCache _portraits = new();
    private void AutoFit_Click(object sender, RoutedEventArgs e)
    {
        _prefs.FleetOverviewAutoFit = !_prefs.FleetOverviewAutoFit;
        ApplyResizeMode();
        RefreshCards();
        MiningDashboardPreferencesStore.Save(_prefs);
    }
    private void Orientation_Click(object sender, RoutedEventArgs e)
    {
        if (_prefs.FleetOverviewVertical) _prefs.FleetOverviewVerticalHeight = Height;
        else if (!_prefs.FleetOverviewAutoFit)
        {
            _prefs.FleetOverviewWidth = Width;
            _prefs.FleetOverviewHeight = Height;
        }
        _prefs.FleetOverviewVertical = !_prefs.FleetOverviewVertical;
        ApplyOrientation();
        RefreshCards();
        MiningDashboardPreferencesStore.Save(_prefs);
    }
    private void ApplyOrientation()
    {
        bool vertical = _prefs.FleetOverviewVertical;
        CardOrientation = vertical ? System.Windows.Controls.Orientation.Vertical : System.Windows.Controls.Orientation.Horizontal;
        // Before detaching, respect the normal horizontal/vertical header choice.
        // After detaching, the real horizontal toolbar belongs to the separate
        // Control window and must remain visible in every card orientation.
        OverviewHeader.Visibility = _controlTile != null || !vertical
            ? Visibility.Visible : Visibility.Collapsed;
        VerticalHeader.Visibility = _controlTile == null && vertical
            ? Visibility.Visible : Visibility.Collapsed;
        MinWidth = vertical ? 260 : OverviewMode == "CHARACTERS" ? 300 : 620;
        ApplyResizeMode();
        if (vertical)
        {
            Width = 260;
            Height = Math.Clamp(_prefs.FleetOverviewVerticalHeight, 250, Math.Max(250, SystemParameters.WorkArea.Height));
            QueuePositionRecovery();
        }
        else if (!_prefs.FleetOverviewAutoFit)
        {
            Width = Math.Max(MinWidth, _prefs.FleetOverviewWidth);
            Height = Math.Max(MinHeight, _prefs.FleetOverviewHeight);
        }
    }

    private readonly DispatcherTimer _positionRecovery = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private bool _draggingOverview;
    private void QueuePositionRecovery()
    {
        _positionRecovery.Stop();
        _positionRecovery.Start();
    }
    internal static System.Drawing.Point RecoverOverviewPosition(System.Drawing.Rectangle bounds, System.Drawing.Rectangle work)
        => new(Math.Clamp(bounds.Left, work.Left, Math.Max(work.Left, work.Right - bounds.Width)),
               Math.Clamp(bounds.Top, work.Top, Math.Max(work.Top, work.Bottom - bounds.Height)));

    private double OverviewWorkHeight()
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        return hwnd == IntPtr.Zero ? SystemParameters.WorkArea.Height
            : System.Windows.Forms.Screen.FromHandle(hwnd).WorkingArea.Height / EveCommandCenter.Interop.DpiHelper.GetScaleFactor(this);
    }
    private void RecoverOverviewPosition()
    {
        if (!IsVisible || _draggingOverview || WindowState != WindowState.Normal) return;
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !EveCommandCenter.Interop.User32.GetWindowRect(hwnd, out var rect)) return;
        var work = System.Windows.Forms.Screen.FromHandle(hwnd).WorkingArea;
        var bounds = System.Drawing.Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
        if (_prefs.FleetOverviewVertical)
        {
            double scale = EveCommandCenter.Interop.DpiHelper.GetScaleFactor(this);
            MaxHeight = Math.Max(MinHeight, work.Height / scale);
        }
        var position = RecoverOverviewPosition(bounds, work);
        if (position.X != bounds.Left || position.Y != bounds.Top)
            EveCommandCenter.Interop.User32.SetWindowPos(hwnd, IntPtr.Zero, position.X, position.Y, 0, 0,
                EveCommandCenter.Interop.User32.SWP_NOSIZE | EveCommandCenter.Interop.User32.SWP_NOZORDER | EveCommandCenter.Interop.User32.SWP_NOACTIVATE);
    }
    private void RecoverPosition_Click(object sender, RoutedEventArgs e) => RecoverOverviewPosition();
    private void Overview_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Alt) == 0) return;
        e.Handled = true;
        MoveOverview();
    }
    private void MoveOverview()
    {
        _draggingOverview = true;
        try { DragMove(); }
        catch (InvalidOperationException) { }
        finally { _draggingOverview = false; QueuePositionRecovery(); }
    }

    private readonly OverviewClientService? _focusManager;
    internal void UpdateActiveClient(IntPtr foreground)
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(() => UpdateActiveClient(foreground), DispatcherPriority.Render); return; }
        foreach (var card in MinerItems.Items.OfType<FleetCard>())
            card.SetActive(foreground != IntPtr.Zero && card.SourceHwnd == foreground);
        if (foreground != _lastOverviewForeground)
        {
            _lastOverviewForeground = foreground;
            MaintainControlTile(foreground);
        }
    }
    private IntPtr _lastOverviewForeground;

    private readonly BackgroundPilotRefresh _backgroundPilots = BackgroundOperations.Current.Pilots;
    private readonly CloudBackupCoordinator _cloudBackupCoordinator =
        CloudBackupCoordinator.Attach();
    private readonly StatTrackerService _tracker;
    private readonly Func<EveWindow[]> _clientSource;
    private readonly MiningIdleWatchdogService _watchdog;
    private readonly MiningDashboardPreferences _prefs;
    private readonly DispatcherTimer _timer;
    private readonly DispatcherTimer _pilotIntelTimer;
    private readonly DispatcherTimer _holdRefreshTimer = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly CancellationTokenSource _holdRefreshLifetime = new();
    private bool _holdRefreshBusy;
    private readonly DispatcherTimer _plexMarketTimer;
    private readonly EveSsoService _pilotSso = new();
    private readonly MiningMarketService _plexMarket = new();

    private readonly Dictionary<string, EveMiningShipIntel>
        _pilotIntel =
            new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, string>
        _portraitUrls =
            new(StringComparer.OrdinalIgnoreCase);

    private readonly string _intelCacheFile = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EVE Command Center", "PilotData", "overview-intel-v2.json");
    private bool _pilotIntelRefreshBusy;
    private bool _plexMarketRefreshBusy;
    private bool _systemFallbackRefreshBusy;
    private DateTime _nextSystemFallbackRefreshUtc = DateTime.MinValue;

    private bool _tileReorderMode;
    private App? RunningApp => System.Windows.Application.Current as App;
    private readonly Dictionary<IntPtr,(FrozenFrame frame,System.Windows.Media.ImageSource image)> _previewImages=new();
    private System.Windows.Point _tileDragStart;
    private string? _tileDragCharacter;

    private readonly Dictionary<string, int> _lastCritCountByCharacter =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _critPulseUntilUtc =
        new(StringComparer.OrdinalIgnoreCase);

    private const string FleetTileDragFormat =
        "EVECommandCenter.FleetTileCharacter";

    private const double ManualOrcaShieldBoostPercent = 19.7;
    private const double PlexBuyHighlightThreshold = 4_500_000.0;

    private static string OverviewVersionText
    {
        get
        {
            Version? version =
                typeof(MiningFleetOverviewWindow)
                    .Assembly
                    .GetName()
                    .Version;

            return version == null
                ? "v?"
                : $"v{version.Major}.{version.Minor}.{version.Build}";
        }
    }

    public MiningFleetOverviewWindow(
        StatTrackerService tracker,
        MiningIdleWatchdogService watchdog,
        MiningDashboardPreferences prefs, Func<EveWindow[]>? clientSource = null)
    {
        _prefs = prefs;
        _clientSource=clientSource??(()=>RunningApp?.OverviewClients??Array.Empty<EveWindow>());
        InitializeComponent();
        _focusManager = RunningApp?.OverviewClientServices;
        if (_focusManager != null) _focusManager.OverviewForegroundChanged += UpdateActiveClient;
        _positionRecovery.Tick += (_, _) => { _positionRecovery.Stop(); RecoverOverviewPosition(); };
        LocationChanged += (_, _) => QueuePositionRecovery();
        BackgroundOperations.Current.Access.Changed += UpdateAccess;
        Closed += (_, _) => BackgroundOperations.Current.Access.Changed -= UpdateAccess;
        UpdateAccess();

        _tracker = tracker;
        _watchdog = watchdog;
        IsVisibleChanged += (_,_) => ApplyCombinedMode();
        StateChanged += (_,_) => ApplyCombinedMode();
        ApplyCombinedMode();

        Topmost = prefs.FleetOverviewTopmost;
        Opacity = Math.Clamp(prefs.FleetOverviewOpacityPercent, 55, 100) / 100.0;

        if (prefs.FleetOverviewX.HasValue && prefs.FleetOverviewY.HasValue)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = prefs.FleetOverviewX.Value;
            Top = prefs.FleetOverviewY.Value;
        }

        Width = Math.Max(MinWidth, prefs.FleetOverviewWidth);
        Height = Math.Max(MinHeight, prefs.FleetOverviewHeight) + (_tracker.RockTracking.Enabled && !prefs.AllowFleetOverviewResize ? 85 : 0);

        try
        {
            if (System.IO.File.Exists(_intelCacheFile))
                foreach (var intel in System.Text.Json.JsonSerializer.Deserialize<List<EveMiningShipIntel>>(System.IO.File.ReadAllText(_intelCacheFile)) ?? new())
                    if (intel.SyncedUtc > DateTimeOffset.UtcNow.AddDays(-7)) _pilotIntel[intel.CharacterName] = intel;
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("[Overview cache] " + ex.Message); }
        ApplyOrientation();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) =>
        {
            MaintainControlTile();
            if ((IsVisible && WindowState != WindowState.Minimized) || _controlTile?.IsVisible == true) RefreshCards();
        };
        _timer.Start();

        _pilotIntelTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMinutes(5)
        };
        _pilotIntelTimer.Tick +=
            async (_, _) =>
                await RefreshPilotIntelAsync();
        _pilotIntelTimer.Start();
        _holdRefreshTimer.Tick += async (_, _) => await RefreshHoldsAsync();
        _holdRefreshTimer.Start();
        _backgroundPilots.Changed += ApplyBackgroundPilotIntel;

        _plexMarketTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMinutes(5)
        };
        _plexMarketTimer.Tick +=
            async (_, _) =>
                await RefreshPlexMarketAsync();
        _plexMarketTimer.Start();

        Loaded +=
            async (_, _) =>
            {
                EnsureSeparateControlWindow();
                RefreshCards();
                QueuePositionRecovery();

                await Task.WhenAll(
                    RefreshPilotIntelAsync(),
                    RefreshPlexMarketAsync());
            };

        SizeChanged += (_, _) =>
        {
            RefreshCards();
            QueuePositionRecovery();
        };

        // The preview wall owns the toolbar lifetime. Closing either closes both.
        Closing += (_, _) => {
            if (_controlTile != null) SaveControlTile();
        };
        Closed += (_, _) =>
        {
            _tileClosing = true;
            if (_controlTile != null) {
                SaveControlTile();
                _controlTile.Close();
                _controlTile = null;
            }
            if (_focusManager != null) _focusManager.OverviewForegroundChanged -= UpdateActiveClient;
            _positionRecovery.Stop();
            _portraits.Dispose();
            _timer.Stop();
            RunningApp?.OverviewClientServices?.SetOverviewCapture(false);
            _previewImages.Clear();
            _pilotIntelTimer.Stop();
            _holdRefreshTimer.Stop();
            _holdRefreshLifetime.Cancel();
            _backgroundPilots.Changed -= ApplyBackgroundPilotIntel;
            _plexMarketTimer.Stop();
            _prefs.FleetOverviewX = Left;
            _prefs.FleetOverviewY = Top;
            if (_prefs.FleetOverviewVertical)
                _prefs.FleetOverviewVerticalHeight = Height;
            else if (!_prefs.FleetOverviewAutoFit)
            {
                _prefs.FleetOverviewWidth = Width;
                _prefs.FleetOverviewHeight = Height;
            }

            MiningDashboardPreferencesStore.Save(_prefs);
        };
    }

    private async Task RefreshPlexMarketAsync()
    {
        if (_plexMarketRefreshBusy)
            return;

        _plexMarketRefreshBusy = true;

        try
        {
            MiningMarketQuote? quote =
                await _plexMarket.EnsureQuoteAsync(
                    "PLEX");

            if (quote == null ||
                (
                    (quote.JitaBestSell ?? 0) <= 0 &&
                    (quote.JitaBestBuy ?? 0) <= 0
                ))
            {
                PlexBuyText.Text = "--";
                PlexSellText.Text = "--";
                PlexBuyText.Foreground =
                    new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(
                            234,
                            247,
                            244));
                PlexMarketBorder.Background =
                    new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(
                            16,
                            29,
                            32));
                PlexMarketBorder.BorderBrush =
                    new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(
                            49,
                            94,
                            103));

                PlexMarketBorder.ToolTip =
                    "Global PLEX market unavailable - no PLEX buy/sell orders were returned." +
                    (
                        string.IsNullOrWhiteSpace(
                            quote?.Error)
                            ? ""
                            : Environment.NewLine +
                              quote.Error
                    );

                return;
            }

            // BUY is what we pay to acquire PLEX: Jita's lowest sell order.
            // SELL is what we receive for an immediate sale: Jita's highest buy.
            double buyPrice =
                quote.JitaBestSell ?? 0;

            double sellPrice =
                quote.JitaBestBuy ?? 0;

            PlexBuyText.Text =
                FormatPlexPrice(
                    buyPrice);

            PlexSellText.Text =
                FormatPlexPrice(
                    sellPrice);

            bool buyZone =
                buyPrice > 0 &&
                buyPrice <=
                    PlexBuyHighlightThreshold;

            if (buyZone)
            {
                PlexMarketBorder.Background =
                    new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(
                            19,
                            52,
                            42));

                PlexMarketBorder.BorderBrush =
                    new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(
                            72,
                            199,
                            142));

                PlexBuyText.Foreground =
                    new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(
                            124,
                            240,
                            181));
            }
            else
            {
                PlexMarketBorder.Background =
                    new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(
                            16,
                            29,
                            32));

                PlexMarketBorder.BorderBrush =
                    new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(
                            49,
                            94,
                            103));

                PlexBuyText.Foreground =
                    new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(
                            234,
                            247,
                            244));
            }

            string age =
                AgeText(
                    Math.Max(
                        0,
                        (DateTime.UtcNow -
                         quote.FetchedAtUtc)
                        .TotalSeconds));

            PlexMarketBorder.ToolTip =
                $"PLEX - Global PLEX Market{Environment.NewLine}" +
                $"BUY PLEX: {buyPrice:N0} ISK (global lowest sell order){Environment.NewLine}" +
                $"SELL PLEX: {sellPrice:N0} ISK (global highest buy order){Environment.NewLine}" +
                $"Buy-zone highlight: {PlexBuyHighlightThreshold:N0} ISK or lower{Environment.NewLine}" +
                $"Market quote refreshed {age} ago.";
        }
        catch (Exception ex)
        {
            PlexBuyText.Text = "--";
            PlexSellText.Text = "--";

            PlexMarketBorder.ToolTip =
                $"PLEX market refresh failed:{Environment.NewLine}" +
                ex.Message;
        }
        finally
        {
            _plexMarketRefreshBusy = false;
        }
    }

    private static string FormatPlexPrice(
        double price)
    {
        if (price <= 0)
            return "--";

        return
            (price / 1_000_000.0)
            .ToString(
                "0.00",
                CultureInfo.InvariantCulture) +
            "M";
    }
    private async Task RefreshMissingSystemsAsync(EveWindow[] clients)
    {
        if (_systemFallbackRefreshBusy ||
            DateTime.UtcNow < _nextSystemFallbackRefreshUtc ||
            clients.Length == 0)
            return;

        OverviewClientService? manager =
            RunningApp?.OverviewClientServices;

        if (manager == null)
            return;

        string[] missing =
            clients
                .Select(client => client.CharacterName)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(name =>
                    string.IsNullOrWhiteSpace(
                        manager.GetOverviewTelemetry(name).SystemName))
                .ToArray();

        if (missing.Length == 0)
        {
            _nextSystemFallbackRefreshUtc =
                DateTime.UtcNow.AddSeconds(30);
            return;
        }

        _systemFallbackRefreshBusy = true;
        _nextSystemFallbackRefreshUtc =
            DateTime.UtcNow.AddSeconds(30);

        try
        {
            IReadOnlyList<EvePilotProfile> profiles =
                await _pilotSso.LoadPilotsAsync();

            var missingSet =
                new HashSet<string>(
                    missing,
                    StringComparer.OrdinalIgnoreCase);

            EvePilotProfile[] wanted =
                profiles
                    .Where(profile =>
                        missingSet.Contains(profile.CharacterName) &&
                        profile.Scopes.Any(scope =>
                            string.Equals(
                                scope,
                                "esi-location.read_location.v1",
                                StringComparison.OrdinalIgnoreCase)))
                    .ToArray();

            using var gate =
                new SemaphoreSlim(2);

            Task[] tasks =
                wanted
                    .Select(async profile =>
                    {
                        await gate.WaitAsync();

                        try
                        {
                            string? system =
                                await _pilotSso
                                    .GetCurrentSystemNameAsync(
                                        profile);

                            if (!string.IsNullOrWhiteSpace(system))
                                manager.UpdateCharacterSystem(
                                    profile.CharacterName,
                                    system);
                        }
                        catch (Exception ex)
                        {
                            System.Diagnostics.Debug.WriteLine(
                                $"[Overview system fallback] {profile.CharacterName}: {ex.Message}");
                        }
                        finally
                        {
                            gate.Release();
                        }
                    })
                    .ToArray();

            await Task.WhenAll(tasks);
        }
        finally
        {
            _systemFallbackRefreshBusy = false;
        }
    }
    private void ApplyBackgroundPilotIntel()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(ApplyBackgroundPilotIntel); return; }
        foreach (var intel in _backgroundPilots.Intel.Values)
        {
            if (!_pilotIntel.TryGetValue(intel.CharacterName, out var old) || intel.SyncedUtc > old.SyncedUtc)
                _pilotIntel[intel.CharacterName] = BackgroundPilotRefresh.MergeSnapshot(old, intel);
            _portraitUrls[intel.CharacterName] = $"https://images.evetech.net/characters/{intel.CharacterId}/portrait?size=64";
        }
        if (!IsMouseOver) RefreshCards();
    }
    private void ResetMiningHold_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { DataContext: MiningHoldSnapshots.Row row } && row.CanReset)
        {
            _tracker.MiningHold.Empty(row.ResetPilot, DateTime.UtcNow);
            RefreshCards();
            e.Handled = true;
        }
    }

    private async Task RefreshHoldsAsync()
    {
        if (_holdRefreshBusy || _holdRefreshLifetime.IsCancellationRequested || !IsVisible || WindowState == WindowState.Minimized) return;
        _holdRefreshBusy = true;
        try
        {
            var operations = BackgroundOperations.Current;
            var profiles = await operations.Sso.LoadPilotsAsync();
            var wanted = new HashSet<string>(_tracker.GetMiningDashboardCharacters(), StringComparer.OrdinalIgnoreCase);
            var candidates = profiles.Where(p => wanted.Contains(p.CharacterName) && operations.SyncSettings.Enabled(p.CharacterId, "pilot") &&
                _pilotIntel.TryGetValue(p.CharacterName, out var intel) && intel.CurrentShip.IsOrca)
                .OrderBy(p => _pilotIntel[p.CharacterName].MiningHoldInventory.ObservedUtc).ToArray();
            using var workers = new SemaphoreSlim(2, 2);
            await Task.WhenAll(candidates.Select(async pilot =>
            {
                await workers.WaitAsync(_holdRefreshLifetime.Token);
                try
                {
                    if (!_pilotIntel.TryGetValue(pilot.CharacterName, out var before)) return;
                    var ship = before.CurrentShip;
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_holdRefreshLifetime.Token);
                    timeout.CancelAfter(TimeSpan.FromMinutes(2));
                    var holds = await operations.Sso.GetShipHoldsAsync(pilot, ship, timeout.Token);
                    if (_holdRefreshLifetime.IsCancellationRequested || !_pilotIntel.TryGetValue(pilot.CharacterName, out var current) ||
                        current.CurrentShip.ShipItemId != ship.ShipItemId) return;
                    if (holds.Mining.ObservedUtc >= current.MiningHoldInventory.ObservedUtc) current.MiningHoldInventory = holds.Mining;
                    if (holds.Fleet.ObservedUtc >= current.FleetHangar.ObservedUtc) current.FleetHangar = holds.Fleet;
                    if (!IsMouseOver) RefreshCards();
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { EsiDiagnostics.Write($"Pilot {pilot.CharacterId} priority hold refresh deferred: {ex.GetType().Name}"); }
                finally { workers.Release(); }
            }));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { EsiDiagnostics.Write("Priority holds deferred: " + ex.GetType().Name); }
        finally { _holdRefreshBusy = false; }
    }

    private async Task RefreshPilotIntelAsync()
    {
        ApplyBackgroundPilotIntel();
        if (_pilotIntelRefreshBusy)
            return;

        _pilotIntelRefreshBusy = true;

        try
        {
            IReadOnlyList<EvePilotProfile> profiles =
                await _pilotSso.LoadPilotsAsync();

            var wanted =
                new HashSet<string>(
                    _tracker.GetMiningDashboardCharacters(),
                    StringComparer.OrdinalIgnoreCase);

            // Linked IDs are already known locally; portraits must not wait on ESI.
            foreach (var profile in profiles)
                _portraitUrls[profile.CharacterName] = $"https://images.evetech.net/characters/{profile.CharacterId}/portrait?size=64";
            foreach (var name in _pilotIntel.Keys.Where(n => !profiles.Any(p => p.CharacterName.Equals(n, StringComparison.OrdinalIgnoreCase))).ToArray())
                _pilotIntel.Remove(name);
            RefreshCards();
            var portraitTask = ResolveMissingPortraitsAsync(wanted.Where(n => !_portraitUrls.ContainsKey(n)).ToArray());

            using var gate = new SemaphoreSlim(2);

            var tasks =
                profiles
                    .Where(
                        profile =>
                            wanted.Contains(
                                profile.CharacterName))
                    .OrderByDescending(profile => _prefs.OrcaShieldBoostModes.ContainsKey(profile.CharacterName))
                    .Select(
                        async profile =>
                        {
                            await gate.WaitAsync();

                            try
                            {
                                var intel = await _pilotSso.GetMiningShipIntelAsync(profile, shipIdentified: ship =>
                                {
                                    if (!_pilotIntel.TryGetValue(profile.CharacterName, out var cached) || cached.CurrentShip.ShipItemId != ship.ShipItemId)
                                        _pilotIntel[profile.CharacterName] = new EveMiningShipIntel { CharacterId=profile.CharacterId, CharacterName=profile.CharacterName, CurrentShip=ship };
                                    if (!IsMouseOver) RefreshCards();
                                }, capacityIdentified: capacity =>
                                {
                                    if (_pilotIntel.TryGetValue(profile.CharacterName, out var current)) current.MiningHoldCapacityM3 = capacity;
                                    if (!IsMouseOver) RefreshCards();
                                });
                                _pilotIntel.TryGetValue(intel.CharacterName, out var previous);
                                _pilotIntel[intel.CharacterName] = BackgroundPilotRefresh.MergeSnapshot(previous, intel);
                                if (!IsMouseOver) RefreshCards();
                                return intel;
                            }
                            catch
                            {
                                return null;
                            }
                            finally
                            {
                                gate.Release();
                            }
                        })
                    .ToArray();

            await Task.WhenAll(tasks);

            // Retain successful data when one pilot fails or ESI is slow.
            try { await System.IO.File.WriteAllTextAsync(_intelCacheFile, System.Text.Json.JsonSerializer.Serialize(_pilotIntel.Values)); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine("[Overview cache] " + ex.Message); }
            await portraitTask;

            if (!IsMouseOver)
                RefreshCards();
        }
        finally
        {
            _pilotIntelRefreshBusy = false;
        }
    }

    private async Task ResolveMissingPortraitsAsync(string[] names)
    {
        if (names.Length == 0) return;
        try
        {
            foreach (var pair in await _pilotSso.ResolveCharacterIdsAsync(names))
                _portraitUrls[pair.Key] = $"https://images.evetech.net/characters/{pair.Value}/portrait?size=64";
        }
        catch { /* Cosmetic lookup cannot prevent fitting data from loading. */ }
    }

    // Uses already-refreshed corporation contract state. No independent ESI calls.
    internal void UpdatePendingContractsBadge(ContractState? state, DateTimeOffset now)
    {
        var snapshot = PendingContractIndicator.Summarize(state, now);
        PendingContractsBadge.Visibility = snapshot.Count > 0
            ? Visibility.Visible : Visibility.Collapsed;
        PendingContractsBadge.ToolTip = snapshot.ToolTip;
    }

    private void Notifications_Click(object sender,RoutedEventArgs e)=>BackgroundOperations.Current.OpenNotifications();
    private void MiningCircles_Click(object sender, RoutedEventArgs e)
    {
        _prefs.ShowMiningCircles = !_prefs.ShowMiningCircles;
        MiningDashboardPreferencesStore.Save(_prefs);
        RefreshCards();
    }
    private void MiningHolds_Click(object sender, RoutedEventArgs e)
    {
        _prefs.ShowMiningHolds = !_prefs.ShowMiningHolds;
        MiningDashboardPreferencesStore.Save(_prefs);
        RefreshCards();
    }

    private void RockToggle_Click(object sender, RoutedEventArgs e)
    {
        bool enabled=!_tracker.RockTracking.Enabled;
        _tracker.RockTracking.Enable(enabled);
        if (!_prefs.FleetOverviewVertical) Height=Math.Max(MinHeight,Height+(enabled?85:-85));
        RefreshCards();
    }
    private void SetRocks_Click(object sender,RoutedEventArgs e)
    {
        if(sender is System.Windows.Controls.Button button && button.DataContext is FleetCard card)
            (System.Windows.Application.Current as App)?.OpenCommandCenterModule("rocks:"+card.Character, () => new RockTrackingWindow(_tracker.RockTracking,card.Character,card.Ore=="-"?"":card.Ore), "ROCKS | "+card.Character);
    }

    private string OverviewMode =>
        _prefs.CharacterOverviewCombatMode is "PVE" or "PVP" ? _prefs.CharacterOverviewCombatMode :
        _prefs.CharacterOverviewMiningMode ? "MINING" : "CHARACTERS";

    private FleetCard CombatCard(string character)
    {
        var data=_tracker.Combat.Snapshot(character);
        _pilotIntel.TryGetValue(character,out var intel);_portraitUrls.TryGetValue(character,out var portrait);
        bool pvp=OverviewMode=="PVP";
        string age=data.AgeSeconds.HasValue?$"Last damage {data.AgeSeconds.Value:N0}s ago":"No combat observed";
        string threat=data.ThreatAgeSeconds.HasValue?$"{data.Threat} - {data.ThreatAgeSeconds:N0}s ago":"No scramble message observed";
        return new FleetCard {
            Character=character,PortraitUrl=portrait??"",ShipText="Ship: "+(intel?.CurrentShip.TypeName??"not synced"),
            Status=data.RecentThreat?"IDLE":pvp&&data.InDps>0?"LATE":pvp?"PVP":"PVE",
            StatusToolTip=$"{age}\n{threat}\nColours reflect recent logged events, not live tackle status. Display mode does not change your alert settings.",
            CombatOut=$"{data.OutDps:N1}",CombatIn=$"{data.InDps:N1}",
            CombatSummary=pvp?$"REPS IN {data.RepIn:N0}/s  OUT {data.RepOut:N0}/s":$"BOUNTIES {_tracker.GetBountySession(character):N0} ISK",
            CombatDetail=$"TAKEN / 30s {data.DamageIn30Seconds:N0}",
            CombatNotice=data.RecentThreat?threat:data.IncomingAgeSeconds.HasValue?
                $"LAST HIT {data.LastIncoming:N0} | {data.IncomingAgeSeconds:N0}s ago":"No incoming hits observed",
            CombatHint="Live shield / armour / hull: unavailable",
            CombatToolTip=$"Logged incoming damage: {data.DamageIn30Seconds:N0} in the last 30 seconds. Peak hit: {data.PeakIn:N0}.\n"+
                (data.IncomingAgeSeconds.HasValue?$"Last incoming hit: {data.LastIncoming:N0}, {data.IncomingAgeSeconds:N0}s ago.\n":"No incoming hits observed.\n")+
                "DPS is actual logged damage over the last 30 seconds, including NPC and player events. Not fitted DPS.\nRepairs are logged remote repairs, not current tank or capacitor.\n"+
                "Live shield, armour and hull health cannot be derived from these logs: local repairs and passive recharge are not fully observed.\n"+
                (intel?.Defense.Available==true?$"Cached fitted HP estimates (not remaining health):\nShield {intel.Defense.ShieldHp:N0} | Armour {intel.Defense.ArmorHp:N0} | Hull {intel.Defense.StructureHp:N0}\nFit snapshot: {intel.SyncedUtc:u}\nEHP ~{intel.Defense.EhpText}; refresh in Pilots.\n":"Fitted HP estimates unavailable; refresh in Pilots.\n")+
                $"Bounties are session log totals, not net profit.\nLast weapon: {data.LastWeapon}\n{threat}\nAmmo quantities, loaded scripts and complete active debuffs are not available live here."
        };
    }

    private bool _refreshingCards;
    private void RefreshCards()
    {
        CircleToggle1.IsChecked = CircleToggle2.IsChecked = _prefs.ShowMiningCircles;
        HoldToggle1.IsChecked = HoldToggle2.IsChecked = _prefs.ShowMiningHolds;

        UpdateAudioButton();
        if(_refreshingCards)return;
        _refreshingCards=true;
        try{RefreshCardsCore();}finally{_refreshingCards=false;}
    }
    private void RefreshCardsCore()
    {
        var cards = new List<FleetCard>();

        double fleetShieldExtension = 0;
        double fleetShieldHarmonizing = 0;
        string fleetBoostSource = "";

        foreach (KeyValuePair<string, EveMiningShipIntel> pair
                 in _pilotIntel)
        {
            if (!pair.Value.IsOrca)
                continue;

            string mode =
                GetOrcaBoostMode(
                    pair.Key);

            if (mode is "EXT" or "BOTH")
            {
                fleetShieldExtension =
                    Math.Max(
                        fleetShieldExtension,
                        pair.Value.ShieldBoost.ExtensionPercent > 0 ? pair.Value.ShieldBoost.ExtensionPercent : ManualOrcaShieldBoostPercent);
            }

            if (mode is "HARM" or "BOTH")
            {
                fleetShieldHarmonizing =
                    Math.Max(
                        fleetShieldHarmonizing,
                        pair.Value.ShieldBoost.HarmonizingPercent > 0 ? pair.Value.ShieldBoost.HarmonizingPercent : ManualOrcaShieldBoostPercent);
            }

            if (mode != "OFF")
            {
                fleetBoostSource =
                    $"{pair.Key}: manual {mode} enabled | " + (pair.Value.ShieldBoost.Configured ? pair.Value.ShieldBoost.SourceText : "fallback assumed 19.7%; burst fit not resolved");
            }
        }
        var clients=_clientSource();
        _ = RefreshMissingSystemsAsync(clients);
        foreach (var character in clients.Select(c=>c.CharacterName).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (OverviewMode is "PVE" or "PVP") {cards.Add(CombatCard(character));continue;}
            var s = _tracker.GetSnapshot(character);

            _pilotIntel.TryGetValue(
                character,
                out EveMiningShipIntel? shipIntel);

            bool isOrca =
                shipIntel?.IsOrca == true;

            string orcaBoostMode =
                isOrca
                    ? GetOrcaBoostMode(
                        character)
                    : "OFF";

            int fittedLaserCount =
                shipIntel?.MiningLaserCount ?? -1;

            var state = _watchdog.GetState(character);
            var crit = _tracker.GetTodayMiningCritSummary(character);
            long residueUnits = _tracker.GetTodayMiningResidue(character);
            double minedUnits = _tracker.GetMiningSessionUnitsByOre(character).Values.Sum();

            double latestCritM3 =
                _tracker.GetLatestCriticalMiningVolumeM3(
                    character);

            bool critPulse = false;
            if (_lastCritCountByCharacter.TryGetValue(character, out int previousCritCount))
            {
                if (crit.Crits > previousCritCount)
                    _critPulseUntilUtc[character] = DateTime.UtcNow.AddSeconds(4);
            }
            _lastCritCountByCharacter[character] = crit.Crits;

            if (_critPulseUntilUtc.TryGetValue(character, out DateTime critPulseUntil))
            {
                if (critPulseUntil > DateTime.UtcNow)
                    critPulse = true;
                else
                    _critPulseUntilUtc.Remove(character);
            }

            ObservedMiningRate droneAverage =
                isOrca
                    ? _tracker.GetObservedMiningAverage(
                        character)
                    : new ObservedMiningRate();

            double displayBaseRate =
                s.BaseM3PerSec > 0
                    ? s.BaseM3PerSec
                    : isOrca &&
                      droneAverage.Ready
                        ? droneAverage.BaseM3PerSec
                        : 0;

            double displayActualRate =
                s.ActualM3PerSec > 0
                    ? s.ActualM3PerSec
                    : isOrca &&
                      droneAverage.Ready
                        ? droneAverage.ActualM3PerSec
                        : 0;

            var laserTiming =
                _tracker.GetMiningLaserTiming(
                    character,
                    shipIntel?.RepresentativeLaserBaseCycleSeconds);
            bool manualAlarmMuted =
                _watchdog.IsCharacterAlarmMuted(
                    character);

            bool automaticSuppression =
                _watchdog
                    .IsCharacterAlarmAutomaticallySuppressed(
                        character);

            bool alarmMuted =
                manualAlarmMuted ||
                automaticSuppression;

            string lastPullAge = laserTiming.LastPullUtc.HasValue
                ? AgeText(Math.Max(
                    0,
                    (DateTime.UtcNow - laserTiming.LastPullUtc.Value).TotalSeconds))
                : "not seen";

            string lastPullClock = laserTiming.LastPullUtc.HasValue
                ? laserTiming.LastPullUtc.Value.ToLocalTime()
                    .ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)
                : "-";

            string laserText;
            string laserToolTip;

            string CrystalForLane(
                int index)
            {
                if (shipIntel == null ||
                    index < 0 ||
                    index >= shipIntel.MiningLasers.Count)
                    return "";

                string crystal =
                    shipIntel.MiningLasers[index]
                        .ShortCrystal;

                return string.IsNullOrWhiteSpace(
                        crystal)
                    ? ""
                    : " " + crystal;
            }

            string fittedLaserDetail =
                shipIntel == null ||
                shipIntel.MiningLasers.Count == 0
                    ? ""
                    : string.Join(
                        Environment.NewLine,
                        shipIntel.MiningLasers.Select(
                            laser =>
                                $"{laser.Slot}: {laser.Name}" +
                                (laser.BaseCycleSeconds > 0
                                    ? $" | module base {laser.BaseCycleSeconds:F2}s" +
                                      (laser.DynamicCycle
                                          ? " (Abyssal dynamic)"
                                          : "")
                                    : "") +
                                (string.IsNullOrWhiteSpace(
                                    laser.ShortCrystal)
                                    ? ""
                                    : $" | crystal {laser.ShortCrystal}")));

            if (isOrca)
            {
                laserText =
                    "DRONE MINING";

                laserToolTip =
                    $"Orca detected from ESI.{Environment.NewLine}" +
                    $"This tile uses drone-mining mode; strip-miner timing is hidden.{Environment.NewLine}" +
                    $"Mining alarm suppression is automatic while this pilot is in the Orca.";
            }
            else if (fittedLaserCount == 0 && !MiningHoldCapacity.IsExhumer(shipIntel?.CurrentShip.ShipTypeId ?? 0))
            {
                laserText =
                    "NO MINING LASERS";

                laserToolTip =
                    $"Current fit contains no mining laser / strip miner in a high slot.{Environment.NewLine}" +
                    $"No laser cycle is shown.";
            }
            else if (
                laserTiming.Ready &&
                laserTiming.Laser1CycleSeconds.HasValue &&
                laserTiming.Laser2CycleSeconds.HasValue)
            {
                laserText =
                    $"L1 {laserTiming.Laser1CycleSeconds.Value:F1}s{CrystalForLane(0)}   " +
                    $"L2 {laserTiming.Laser2CycleSeconds.Value:F1}s{CrystalForLane(1)}";

                laserToolTip =
                    $"Observed effective mining cycle from EVE pull timestamps, constrained by the fitted module's Dogma duration.{Environment.NewLine}" +
                    $"L1: {laserTiming.Laser1CycleSeconds:F2}s{CrystalForLane(0)}{Environment.NewLine}" +
                    $"L2: {laserTiming.Laser2CycleSeconds:F2}s{CrystalForLane(1)}{Environment.NewLine}" +
                    $"Fitted mining lasers detected: " +
                    (fittedLaserCount >= 0
                        ? fittedLaserCount.ToString(
                            CultureInfo.InvariantCulture)
                        : "unknown - reconnect for assets") +
                    $"{Environment.NewLine}" +
                    $"Last pull: {lastPullAge} ago at {lastPullClock}." +
                    (string.IsNullOrWhiteSpace(fittedLaserDetail)
                        ? ""
                        : $"{Environment.NewLine}{Environment.NewLine}{fittedLaserDetail}");
            }
            else
            {
                string crystalSummary =
                    shipIntel == null
                        ? ""
                        : string.Join(
                            "/",
                            shipIntel.MiningLasers
                                .Select(
                                    laser =>
                                        laser.ShortCrystal)
                                .Where(
                                    crystal =>
                                        !string.IsNullOrWhiteSpace(
                                            crystal)));

                laserText =
                    fittedLaserCount > 0
                        ? $"{fittedLaserCount} LASER(S)" +
                          (string.IsNullOrWhiteSpace(
                              crystalSummary)
                              ? ""
                              : $" {crystalSummary}") +
                          " | learning"
                        : "L1 --   L2 --";

                laserToolTip =
                    $"Cycle timing is collecting stable samples.{Environment.NewLine}" +
                    $"Last pull: {lastPullAge} ago at {lastPullClock}.{Environment.NewLine}" +
                    (shipIntel?.AssetsAvailable == true
                        ? $"Fitted mining lasers detected: {fittedLaserCount}."
                        : "Reconnect this pilot for asset access to verify the fitted laser count.");
            }

            string laserPrimaryText =
                laserText;

            string laserPrimaryCrystal =
                "";

            string laserSecondaryText =
                "";

            string laserSecondaryCrystal =
                "";

            if (!isOrca &&
                (fittedLaserCount != 0 || MiningHoldCapacity.IsExhumer(shipIntel?.CurrentShip.ShipTypeId ?? 0)) &&
                laserTiming.Ready &&
                laserTiming.Laser1CycleSeconds.HasValue &&
                laserTiming.Laser2CycleSeconds.HasValue)
            {
                laserPrimaryCrystal =
                    CrystalForLane(0)
                        .Trim();

                laserSecondaryCrystal =
                    CrystalForLane(1)
                        .Trim();

                laserPrimaryText =
                    $"L1 {laserTiming.Laser1CycleSeconds.Value:F1}s" +
                    (
                        string.IsNullOrWhiteSpace(
                            laserPrimaryCrystal)
                            ? ""
                            : " "
                    );

                laserSecondaryText =
                    "   " +
                    $"L2 {laserTiming.Laser2CycleSeconds.Value:F1}s" +
                    (
                        string.IsNullOrWhiteSpace(
                            laserSecondaryCrystal)
                            ? ""
                            : " "
                    );
            }

            // Exhumers can have stale/missing fitted assets after a refit. Let log evidence
            // learn up to two streams; Build never invents activity from the slot count alone.
            int trackedLaserCount = fittedLaserCount <= 0 && MiningHoldCapacity.IsExhumer(shipIntel?.CurrentShip.ShipTypeId ?? 0) ? 2 : fittedLaserCount;
            var rings = _tracker.GetMiningRings(character, trackedLaserCount, isOrca, alarmMuted, shipIntel?.CurrentShip.ShipItemId ?? 0);
            var crystalLabels = shipIntel?.MiningLasers.Select(l => l.ShortCrystal).Where(c => !string.IsNullOrWhiteSpace(c)).Distinct().ToArray() ?? Array.Empty<string>();
            string crystalLabel = crystalLabels.Length > 0 ? "Type " + string.Join(" / ", crystalLabels) :
                shipIntel?.MiningLasers.Any(l => l.Name.Contains("ORE", StringComparison.OrdinalIgnoreCase)) == true ? "ORE" : fittedLaserCount <= 0 ? "Fit pending" : "Crystal ?";
            rings = rings.Select(r => r with { CrystalText = crystalLabel,
                Detail = r.Detail + "\nFitted crystals: " + crystalLabel + ". Crystal labels describe the fit; logs do not identify physical module slots." }).ToArray();
            var holdRows = new List<MiningHoldSnapshots.Row>();
            if (shipIntel != null && MiningHoldCapacity.HasLiveMiningHold(shipIntel.CurrentShip.ShipTypeId))
            {
                _tracker.MiningHold.Configure(character, shipIntel.CurrentShip.ShipItemId, DateTime.UtcNow);
                if (_prefs.ShowMiningHolds)
                {
                    var logged = _tracker.MiningHold.Present(character, shipIntel.MiningHoldCapacityM3,
                        ore => _tracker.TryGetMiningQuote(ore, out var quote) ? (quote.UnitVolumeM3, quote.CompressedUnitVolumeM3) : (0, 0));
                    // Miners retain their original log-based cargo and Reset button.
                    // Manual transfers into an Orca do NOT appear in the mining logs.
                    // ESI can supply a delayed SpecializedOreHold inventory instead.
                    var esi = shipIntel.MiningHoldInventory;
                    bool usableOrcaSnapshot = isOrca && esi.Complete && esi.Supported &&
                        esi.ObservedUtc != default && esi.ObservedUtc <= DateTimeOffset.UtcNow.AddMinutes(5) &&
                        double.IsFinite(esi.UsedM3) && esi.UsedM3 >= 0 &&
                        double.IsFinite(esi.BaseCapacityM3) && esi.BaseCapacityM3 > 0;
                    if (usableOrcaSnapshot)
                    {
                        // Existing ESI snapshot capacity is unskilled hull base.
                        // Display the same adjusted capacity already used by the tile.
                        var corrected = new EveShipHoldSnapshot {
                            UsedM3 = esi.UsedM3,
                            BaseCapacityM3 = shipIntel.MiningHoldCapacityM3 > 0
                                ? shipIntel.MiningHoldCapacityM3 : esi.BaseCapacityM3,
                            Complete = true, Supported = true,
                            ObservedUtc = esi.ObservedUtc, Detail = esi.Detail
                        };
                        var cached = MiningHoldSnapshots.Present("Mining", corrected, DateTimeOffset.UtcNow, true);
                        // No Reset control for cached ESI: Reset only clears log estimates.
                        holdRows.Add(cached with {
                            Detail = cached.Detail +
                                "\nOrca transfers from other ships are not visible in mining logs. " +
                                "The ESI asset snapshot can be delayed by its cache. " +
                                "\nIndependent log-only estimate: " + logged.VolumeText
                        });
                    }
                    else
                    {
                        // ESI unavailable: use the log estimate with explicit warning.
                        holdRows.Add(logged with {
                            ResetPilot = character,
                            EvidenceTag = isOrca && logged.EvidenceTag == "LOG" ? "LOG?" : logged.EvidenceTag,
                            Detail = logged.Detail + (isOrca
                                ? "\nOrca transfers from other ships are not logged. " +
                                  "No usable ESI mining-hold snapshot is available."
                                : "")
                        });
                    }
                }
            }
            // Never render Orca Fleet Hangar: its ESI inventory is delayed and
            // the second cargo row unnecessarily enlarged every mining tile.

            string statusText = isOrca
                ? "Drone mining"
                : alarmMuted
                    ? (state.AgeSeconds > 0
                        ? $"Muted - {AgeText(state.AgeSeconds)}"
                        : "Muted")
                    : state.Kind switch
                {
                    MiningIdleKind.Mining => "Stable",
                    MiningIdleKind.Late => $"Late - {AgeText(state.AgeSeconds)}",
                    MiningIdleKind.Degraded => "Yield drop",
                    MiningIdleKind.Idle => $"Idle - {AgeText(state.AgeSeconds)}",
                    _ => "Waiting"
                };

            string statusToolTip = isOrca
                ? $"Orca drone mining detected.{Environment.NewLine}" +
                  $"Mining-drone pull spacing changes with drone travel distance, so the no-pull alarm is automatically suppressed."
                : alarmMuted
                    ? $"Alarm is muted for {character}.{Environment.NewLine}" +
                      $"Last mining pull: {lastPullAge} ago at {lastPullClock}."
                    : state.Kind switch
                {
                    MiningIdleKind.Mining =>
                        $"Mining is stable.{Environment.NewLine}" +
                        $"Last mining pull: {lastPullAge} ago at {lastPullClock}.",
                    MiningIdleKind.Late =>
                        $"Mining pull is late.{Environment.NewLine}" +
                        $"Last mining pull: {lastPullAge} ago at {lastPullClock}.",
                    MiningIdleKind.Degraded =>
                        $"Yield drop detected; baseline is being relearned.{Environment.NewLine}" +
                        $"Last mining pull: {lastPullAge} ago at {lastPullClock}.",
                    MiningIdleKind.Idle =>
                        $"Mining appears idle.{Environment.NewLine}" +
                        $"Last mining pull: {lastPullAge} ago at {lastPullClock}.",
                    _ =>
                        $"No mining pull has been observed yet.{Environment.NewLine}" +
                        $"Current displayed rate is zero until a pull arrives.{Environment.NewLine}" +
                        $"Last mining pull: {lastPullAge} ago at {lastPullClock}."
                };

            _portraitUrls.TryGetValue(
                character,
                out string? portraitUrl);

            string iskPerHourFull =
                StatTrackerService.FormatIskPerHour(
                    s.BestIskPerHour);

            string iskPerHourCompact =
                iskPerHourFull == "-"
                    ? "warming"
                    : iskPerHourFull.Replace(
                        " ISK/hr",
                        "/h",
                        StringComparison.Ordinal);

            var rocks = _tracker.RockTracking.Get(character);
            cards.Add(new FleetCard
            {
                RockVisibility = _tracker.RockTracking.Enabled ? Visibility.Visible : Visibility.Collapsed,
                Rock1Text = "L1 " + rocks[0].Text, Rock2Text = "L2 " + rocks[1].Text,
                Rock1Percent = rocks[0].Percent, Rock2Percent = rocks[1].Percent,
                Rock1Note = rocks[0].Note, Rock2Note = rocks[1].Note,
                Character = character,
                PortraitUrl = portraitUrl ?? "",
                ShipText =
                    string.IsNullOrWhiteSpace(
                        shipIntel?.CurrentShip.TypeName)
                        ? (_pilotIntelRefreshBusy ? "Ship: syncing..." : "Ship: not synced")
                        : "Ship: " +
                          shipIntel.CurrentShip.TypeName,
                ShipToolTip =
                    shipIntel == null
                        ? "Connect this character in Pilot Command Center to sync ship and fitting data."
                        : shipIntel.CurrentShip.DisplayName + (shipIntel.SyncedUtc == default ? "\nFitting data is syncing..." : $"\nLast successful sync: {shipIntel.SyncedUtc.ToLocalTime():dd MMM HH:mm} (cached while refreshing)") +
                          (shipIntel.AssetsAvailable
                              ? $"{Environment.NewLine}Asset/fitting access available."
                              : shipIntel.SyncedUtc == default ? "" : $"{Environment.NewLine}Reconnect for asset access to identify fitted mining lasers."),
                Ore = string.IsNullOrWhiteSpace(s.CurrentOre) ? "-" : s.CurrentOre,
                BaseText =
                    $"{Math.Max(0, displayBaseRate).ToString("N1", CultureInfo.CurrentCulture)} m3/s",
                ActualText =
                    $"{Math.Max(0, displayActualRate).ToString("N1", CultureInfo.CurrentCulture)} m3/s",
                ResidueUnits = residueUnits,
                MinedUnits = minedUnits,
                CritText = crit.Cycles > 0 ? crit.ToString() : "-",
                CritM3Text =
                    latestCritM3 > 0
                        ? "  " +
                          (
                              latestCritM3 >= 1_000_000
                                  ? (latestCritM3 / 1_000_000.0).ToString(
                                        "0.##",
                                        CultureInfo.CurrentCulture) +
                                    "m"
                                  : latestCritM3 >= 1_000
                                      ? (latestCritM3 / 1_000.0).ToString(
                                            "0.##",
                                            CultureInfo.CurrentCulture) +
                                        "k"
                                      : latestCritM3.ToString(
                                            "N0",
                                            CultureInfo.CurrentCulture)
                          ) +
                          " m3"
                        : "",

                CritPulse = critPulse,
                ValueText = s.SessionBestValue > 0
                    ? StatTrackerService.FormatNumber(s.SessionBestValue)
                    : "-",
                BuybackText = s.SessionBuybackValue > 0
                    ? StatTrackerService.FormatNumber(s.SessionBuybackValue)
                    : "-",
                IskPerHourText =
                    iskPerHourCompact,
                IskPerHourToolTip =
                    iskPerHourFull == "-"
                        ? "Live mining value rate is warming up. ECC needs enough recent completed mining intervals and an available enabled-market quote."
                        : $"Live mining value rate: {iskPerHourFull}.{Environment.NewLine}" +
                          "This is the existing rolling Best ISK/hr estimate from recent completed mining pulls using the better enabled Jita/Amarr quote. It is not the session-average profit.",
                AlarmMuted = alarmMuted,
                // Keep the DRONE badge enabled so WPF does not wash out the
                // intentionally bright blue/cyan style. Orca clicks are
                // ignored by AlarmToggle_Click.
                AlarmEnabled = true,
                AlarmButtonText = isOrca
                    ? "DRONE"
                    : manualAlarmMuted
                        ? "ALARM OFF"
                        : "ALARM ON",
                AlarmToolTip = isOrca
                    ? "DRONE MINING: idle-pull alarm is automatically suppressed. This is an indicator, not an alarm toggle."
                    : manualAlarmMuted
                        ? $"Enable mining alarms for {character}"
                        : $"Mute mining alarms for {character}",
                Status = alarmMuted ? "MUTED" : state.Label,
                StatusText = statusText,
                StatusToolTip = statusToolTip,
                LaserText = laserText,
                LaserPrimaryText = laserPrimaryText,
                LaserPrimaryCrystal = laserPrimaryCrystal,
                LaserSecondaryText = laserSecondaryText,
                LaserSecondaryCrystal = laserSecondaryCrystal,
                LaserToolTip = laserToolTip + "\nRings independently track inferred mining streams, not physical module slots. Hover each ring for its confidence and timing.",
                StatusRings = rings,
                CompactClassicVisibility = !_prefs.ShowMiningCircles && rings.Count > 0 ? Visibility.Visible : Visibility.Collapsed,
                RingsVisibility = !_prefs.ShowMiningCircles || rings.Count == 0 ? Visibility.Collapsed : Visibility.Visible,
                LaserFallbackVisibility = rings.Count == 0 ? Visibility.Visible : Visibility.Collapsed,
                HoldRows = holdRows,
                EhpText =
                    shipIntel?.Defense.Available == true
                        ? shipIntel.Defense
                            .ApplyShieldCommandBoost(
                                fleetShieldExtension,
                                fleetShieldHarmonizing)
                            .EhpText +
                          (
                              fleetShieldExtension > 0 ||
                              fleetShieldHarmonizing > 0
                                  ? "*"
                                  : ""
                          )
                        : "EHP --",
                EhpToolTip =
                    shipIntel?.Defense.Available == true
                        ? shipIntel.Defense
                            .ApplyShieldCommandBoost(
                                fleetShieldExtension,
                                fleetShieldHarmonizing)
                            .ToolTip + $"\nFit snapshot: {shipIntel.SyncedUtc.ToLocalTime():dd MMM yyyy HH:mm}. Last successful data is retained while refreshing.\n" +
                          (
                              fleetShieldExtension > 0 ||
                              fleetShieldHarmonizing > 0
                                  ? $"{Environment.NewLine}{Environment.NewLine}* Manual Orca shield boost is ON. The fleet estimate assumes that burst is active, in range and affecting this pilot.{Environment.NewLine}" +
                                    $"Extension/HP: {fleetShieldExtension:F1}% | Harmonizing/RES: {fleetShieldHarmonizing:F1}%{Environment.NewLine}" +
                                    fleetBoostSource
                                  : ""
                          )
                        : _pilotIntelRefreshBusy ? "Fitting data is syncing; EHP will appear as this pilot finishes loading." : "Fit EHP unavailable. Check the pilot link and asset access.",
                IsDroneMining = isOrca,
                BoostMode = orcaBoostMode,
                BoostButtonText =
                    orcaBoostMode switch
                    {
                        "HARM" => "RES",
                        "EXT" => "HP",
                        "BOTH" => "BOTH",
                        _ => "BOOST -"
                    },
                BoostToolTip =
                    isOrca
                        ? "Manual live shield-command state.\n" +
                          "Click cycles: OFF -> RES -> HP -> BOTH -> OFF.\n\n" +
                          "RES = Shield Harmonizing resistance boost.\n" +
                          "HP = Shield Extension capacity boost; uses fitted burst and pilot skills when resolved, otherwise assumes 19.7%.\n" +
                          "This manual state is used for fleet EHP because ESI cannot confirm whether a burst is actually running/in range."
                        : "",
                OreToolTip =
                    $"Current ore: {(string.IsNullOrWhiteSpace(s.CurrentOre) ? "-" : s.CurrentOre)}{Environment.NewLine}" +
                    $"Last mining pull: {lastPullAge} ago at {lastPullClock}.",
                BaseToolTip =
                    $"BASE = normal logged mining yield. Separate critical bonus lines add zero to BASE.{Environment.NewLine}" +
                    $"Current BASE: {displayBaseRate:F1} m3/s | measured span: {s.MiningRateSeconds:F1}s{Environment.NewLine}" +
                    "Average: completed intervals around the latest 90 seconds (up to 2 minutes of retained logs). Nearby pulls are grouped; the first boundary yield is excluded. This includes logged mining drones and is not a fitted-module simulation.\n" +
                    (isOrca && s.BaseM3PerSec <= 0 && droneAverage.Ready
                        ? $"Using longer observed drone-mining average ({droneAverage.SampleCount} pulls).{Environment.NewLine}"
                        : "") +
                    $"Last mining pull: {lastPullAge} ago at {lastPullClock}.",
                RealToolTip =
                    $"REAL = observed log yield including critical pulls.{Environment.NewLine}" +
                    $"Current REAL: {displayActualRate:F1} m3/s{Environment.NewLine}" +
                    "Same completed-interval window as BASE; critical yield is included in the numerator. Partial cycles and changed fits can affect the average.\n" +
                    (isOrca && s.ActualM3PerSec <= 0 && droneAverage.Ready
                        ? $"Using longer observed drone-mining average ({droneAverage.SampleCount} pulls).{Environment.NewLine}"
                        : "") +
                    $"Last mining pull: {lastPullAge} ago at {lastPullClock}.",
                ProfitToolTip =
                    $"Session market-value estimate: {s.SessionBestValue:N0} ISK.{Environment.NewLine}" +
                    (iskPerHourFull == "-"
                        ? "Live ISK/hr is still warming up."
                        : $"Live rolling value rate: {iskPerHourFull}.") +
                    Environment.NewLine +
                    $"Today's {FormatWaste(residueUnits, minedUnits)}: {residueUnits:N0} residue units / {minedUnits:N0} collected ore units. Unit-based ratio, not volume.{Environment.NewLine}" +
                    "Open Mining Command Center for the detailed market breakdown.",
                BuybackToolTip =
                    $"Session buyback-value estimate: {s.SessionBuybackValue:N0} ISK.",
                CritToolTip = crit.Cycles > 0
                    ? $"Critical mining today: {crit}.{Environment.NewLine}" +
                      (latestCritM3 > 0
                          ? $"Latest critical pull: {latestCritM3:N0} m3.{Environment.NewLine}"
                          : "") +
                      $"Estimated critical bonus volume today: {s.MiningCritBonusM3:N1} m3."
                    : "No mining pulls recorded for today's critical summary yet."
            });
        }

        var savedOrder =
            (_prefs.FleetTileOrder ?? new List<string>())
                .Where(
                    name =>
                        !string.IsNullOrWhiteSpace(name))
                .Distinct(
                    StringComparer.OrdinalIgnoreCase)
                .ToList();

        var savedIndex =
            savedOrder
                .Select(
                    (name, index) =>
                        new
                        {
                            Name = name,
                            Index = index
                        })
                .ToDictionary(
                    item => item.Name,
                    item => item.Index,
                    StringComparer.OrdinalIgnoreCase);


        // Combined character previews must keep a stable physical tile order.
        // Preserve the current on-screen sequence across refreshes unless the user
        // explicitly saved a custom order. Live ship/intel changes must never move a
        // card to a different click coordinate or force native preview recreation.
        var existingCombinedIndex =
            MinerItems.ItemsSource is IEnumerable<FleetCard> existingCards
                ? existingCards
                    .Select((card, index) => new { card.Character, Index = index })
                    .ToDictionary(
                        item => item.Character,
                        item => item.Index,
                        StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        var ordered =
            cards
                .OrderBy(
                    card =>
                        savedIndex.ContainsKey(
                            card.Character)
                            ? 0
                            : 1)
                .ThenBy(
                    card =>
                        savedIndex.TryGetValue(
                            card.Character,
                            out int index)
                            ? index
                            : int.MaxValue)
                .ThenBy(
                    card =>
                                    existingCombinedIndex.TryGetValue(
                            card.Character,
                            out int existingIndex)
                            ? existingIndex
                            : int.MaxValue)

                .ThenBy(
                    card => card.Character,
                    StringComparer.OrdinalIgnoreCase)
                .ToList();

        int minerCount = ordered.Count;

        double cardWidth = 216;
        const double cardGap = 6;
        const double windowChrome = 44;

        foreach (var card in ordered) {
            card.CardWidth = cardWidth;
            card.CardPadding = new Thickness(8, _prefs.FleetOverviewVertical ? 3 : 6, 8, _prefs.FleetOverviewVertical ? 3 : 6);
            card.CardMargin = new Thickness(0, 0, 6, _prefs.FleetOverviewVertical ? 3 : 6);
            // Preview-only cards should follow their actual thumbnail/content height.
            // Keep the existing deliberate minimum for PvE and PvP cards.
            card.CardMinHeight = _prefs.FleetOverviewVertical || OverviewMode == "MINING" || OverviewMode == "CHARACTERS"
                ? 0 : 252 + (_tracker.RockTracking.Enabled ? 85 : 0);
            card.PreviewHeight = _prefs.FleetOverviewVertical ? 60 : 115;
            card.DetailedMiningVisibility = !_prefs.FleetOverviewVertical && OverviewMode == "MINING" ? Visibility.Visible : Visibility.Collapsed;
            card.CompactMiningVisibility = _prefs.FleetOverviewVertical && OverviewMode == "MINING" ? Visibility.Visible : Visibility.Collapsed;
            card.CanSwitch = true;
            bool compact=OverviewMode=="CHARACTERS";
            card.MiningVisibility=OverviewMode=="MINING"?Visibility.Visible:Visibility.Collapsed;
            card.HoldVisibility = _prefs.ShowMiningHolds && OverviewMode == "MINING" && card.HoldRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            card.CombatVisibility=OverviewMode is "PVE" or "PVP"?Visibility.Visible:Visibility.Collapsed;
            card.PreviewVisibility=compact?Visibility.Visible:Visibility.Collapsed;
            if(OverviewMode!="MINING")card.RockVisibility=Visibility.Collapsed;
            var client=clients.FirstOrDefault(c=>string.Equals(c.CharacterName,card.Character,StringComparison.OrdinalIgnoreCase));
            card.SourceHwnd=client?.Hwnd??IntPtr.Zero;
            card.LivePreview=compact&&_prefs.CharacterOverviewLivePreview;
            card.IsActive=true&&client!=null&&client.Hwnd==EveCommandCenter.Interop.User32.GetForegroundWindow();

            var telemetry=RunningApp?.OverviewClientServices?.GetOverviewTelemetry(card.Character) ?? default;
            card.SystemTransitionActive=telemetry.SystemTransitionActive;
            card.SystemText=
                telemetry.SystemTransitionActive &&
                !string.IsNullOrWhiteSpace(telemetry.SystemTransitionText)
                    ? telemetry.SystemTransitionText
                    : string.IsNullOrWhiteSpace(telemetry.SystemName)
                        ? "System: -"
                        : "System: "+telemetry.SystemName;
            card.PreviewFpsText=telemetry.FpsText??"";
            card.PreviewTelemetryText=string.Join("  ",new[]{card.SystemText,telemetry.ProcessText??""}.Where(x=>!string.IsNullOrWhiteSpace(x)));
            card.AlertCount=telemetry.AlertCount;
            card.AlertPending=telemetry.AlertCount>0;
            card.AlertActive=telemetry.AlertActive;
            card.AlertSeverity=telemetry.AlertSeverity??"";
            card.AlertBadgeText=telemetry.AlertCount>99?"99+":telemetry.AlertCount.ToString(CultureInfo.InvariantCulture);

            if(compact&&client!=null) {card.Preview=PreviewImage(client.Hwnd);card.PreviewNote=EveCommandCenter.Interop.User32.IsIconic(client.Hwnd)?"Minimized - last snapshot":card.LivePreview?"LIVE - click to switch":card.Preview==null?"Waiting for snapshot":"Snapshot - click to switch";}
        }
        foreach(var hwnd in _previewImages.Keys.Where(h=>!clients.Any(c=>c.Hwnd==h)).ToArray())_previewImages.Remove(hwnd);

        ApplyResizeMode();

        var fleetValue=_tracker.GetTodayFleetMiningValue();
        string todayShort = fleetValue.Value >= 1_000_000_000d
            ? $"{fleetValue.Value / 1_000_000_000d:N2}B"
            : fleetValue.Value >= 1_000_000d
                ? $"{fleetValue.Value / 1_000_000d:N2}M"
                : fleetValue.Value >= 1_000d
                    ? $"{fleetValue.Value / 1_000d:N1}K"
                    : $"{fleetValue.Value:N0}";
        FleetTodayProfit.Text=$"TODAY AVG ~{todayShort} ISK"+(fleetValue.MissingQuotes>0?" *":"");
        UpdateCompactDeck(fleetValue.Value);
        FleetTodayProfit.ToolTip=$"CCP ESI average-price valuation of today's mined ore: {fleetValue.Value:N0} ISK, including offline miners. Uses the compressed type's average when the quote is for compressed ore. Mining day starts at 04:00 local. Cumulative mined volume is NOT current inventory holdings or realized cash. Before fees and costs. {fleetValue.MissingQuotes} ore types lack CCP average prices (asterisk means partial). Jita/Amarr market and buyback prices are still available in the mining dashboard.";
        DayText.Text = $"DAY {_tracker.GetMiningDayLabel()}";
        // One-second overview refresh reuses the background service's cached ESI result.
        // The nullable accessor avoids creating background polling in isolated UI tests.
        UpdatePendingContractsBadge(BackgroundOperations.Existing?.Contracts.State, DateTimeOffset.UtcNow);
        UpdatedText.Text =
            _tileReorderMode
                ? "Drag tiles to reorder | click DONE when finished"
                : OverviewVersionText +
                  " | EVE " +
                  DateTime.UtcNow.ToString(
                      "HH:mm:ss",
                      CultureInfo.InvariantCulture) +
                  " | LOCAL " +
                  DateTime.Now.ToString(
                      "HH:mm:ss",
                      CultureInfo.InvariantCulture) +
                  " | " +
                  cards.Count +
                  " " +
                  "clients";

        MinWidth = _prefs.FleetOverviewVertical ? 260 : OverviewMode == "CHARACTERS" ? 300 : 620;
        if (_prefs.FleetOverviewAutoFit && !_prefs.FleetOverviewVertical)
        {
            double desiredWidth = minerCount > 0
                ? windowChrome +
                  minerCount * (cardWidth + cardGap)
                : 620;

            desiredWidth = Math.Max(MinWidth, desiredWidth);
            desiredWidth=Math.Min(desiredWidth,Math.Max(MinWidth,SystemParameters.WorkArea.Width));

            if (Math.Abs(Width - desiredWidth) > 1)
                Width = desiredWidth;

            // Height is intentionally NOT assigned here. In automatic mode WPF
            // measures the larger fonts, labels and alarm button and grows the
            // window just enough to fit them. This prevents future font/layout
            // changes from reintroducing clipping.

            // If the wall grows near the right edge of the Windows virtual desktop,
            // slide it left instead of clipping the new miner tile.
            double virtualLeft = SystemParameters.VirtualScreenLeft;
            double virtualRight =
                SystemParameters.VirtualScreenLeft +
                SystemParameters.VirtualScreenWidth;

            if (Left + Width > virtualRight)
                Left = Math.Max(virtualLeft, virtualRight - Width);
        }

        foreach (var card in ordered)
            card.Portrait = _portraits.Get(card.PortraitUrl);

        // Preserve the visual tree (tooltips, hover and native thumbnail handles) across ticks.
        if (MinerItems.ItemsSource is List<FleetCard> existing &&
            existing.Select(c=>c.Character).SequenceEqual(ordered.Select(c=>c.Character)))
            for (int i=0;i<existing.Count;i++) existing[i].UpdateFrom(ordered[i]);
        else MinerItems.ItemsSource = ordered;


    }

    private void ApplyResizeMode()
    {
        VerticalFitButton.Content = _prefs.FleetOverviewAutoFit ? "AUTO FIT: LOCKED" : "SIZE: MANUAL";
        CompactFitButton.Content = VerticalFitButton.Content;

        MinerScroll.VerticalScrollBarVisibility = _prefs.FleetOverviewVertical
            ? System.Windows.Controls.ScrollBarVisibility.Auto : System.Windows.Controls.ScrollBarVisibility.Disabled;
        if (_prefs.FleetOverviewVertical)
        {
            SizeToContent = _prefs.FleetOverviewAutoFit ? SizeToContent.Height : SizeToContent.Manual;
            ResizeMode = _prefs.FleetOverviewAutoFit ? ResizeMode.NoResize : ResizeMode.CanResizeWithGrip;
            if (_prefs.FleetOverviewAutoFit) Width = 260;
            MinHeight = 250;
            MaxHeight = Math.Max(250, OverviewWorkHeight());
            if (Height > MaxHeight) Height = MaxHeight;
            MinerScroll.HorizontalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Disabled;
            return;
        }

        if (!_prefs.FleetOverviewAutoFit)
        {
            // Manual mode behaves like a normal window again.
            SizeToContent = SizeToContent.Manual;
            ResizeMode = ResizeMode.CanResizeWithGrip;
            MinHeight = 142;
            MaxHeight = double.PositiveInfinity;

            if (MinerScroll != null)
            {
                MinerScroll.HorizontalScrollBarVisibility =
                    System.Windows.Controls.ScrollBarVisibility.Auto;
            }
        }
        else
        {
            // Automatic mode owns the width while WPF owns the height.
            // Any larger font, DPI scale or future extra row automatically
            // increases the wall height instead of clipping the controls.
            ResizeMode = ResizeMode.NoResize;
            MinHeight = 142;
            MaxHeight = double.PositiveInfinity;
            SizeToContent = SizeToContent.Height;

            if (MinerScroll != null)
            {
                MinerScroll.HorizontalScrollBarVisibility =
                    System.Windows.Controls.ScrollBarVisibility.Auto;
            }
        }
    }

    private System.Windows.Media.ImageSource? PreviewImage(IntPtr hwnd)
    {
        var frame=RunningApp?.OverviewClientServices?.OverviewFrame(hwnd);
        if(frame==null)return null;
        if(_previewImages.TryGetValue(hwnd,out var cached)&&ReferenceEquals(cached.frame,frame))return cached.image;
        using var bitmap=frame.Copy();if(bitmap==null)return cached.image;
        using var stream=new System.IO.MemoryStream();bitmap.Save(stream,System.Drawing.Imaging.ImageFormat.Bmp);stream.Position=0;
        var image=new System.Windows.Media.Imaging.BitmapImage();image.BeginInit();image.CacheOption=System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;image.StreamSource=stream;image.DecodePixelWidth=360;image.EndInit();image.Freeze();
        _previewImages[hwnd]=(frame,image);return image;
    }
    internal void ReassertPreviewModeForWorkspace()
    {
        if (_controlTile == null && !IsLoaded && !IsVisible) return;
        RunningApp?.OverviewClientServices?.SetOverviewCapture(IsVisible && WindowState != WindowState.Minimized && OverviewMode == "CHARACTERS" && !_prefs.CharacterOverviewLivePreview);
    }

    private void ApplyCombinedMode()
    {
        if (_controlTile != null || IsLoaded || IsVisible) RunningApp?.OverviewClientServices?.SetOverviewCapture(IsVisible && WindowState != WindowState.Minimized && OverviewMode=="CHARACTERS"&&!_prefs.CharacterOverviewLivePreview);
        CompactActions.Visibility=Visibility.Visible;
        LiveBadge.Visibility=DayText.Visibility=PlexMarketBorder.Visibility=FleetTodayProfit.Visibility=Visibility.Visible;
        LivePreviewButton.Content = _prefs.CharacterOverviewLivePreview ? "PREVIEW: LIVE" : "PREVIEW: SNAPSHOT";
        LivePreviewButton.ToolTip = _prefs.CharacterOverviewLivePreview
            ? "Real-time Windows DWM thumbnails, Choose Snapshot from the menu for periodic captures. Minimized or unresponsive clients cannot supply live frames."
            : "Choose Live from the menu to enable real-time Windows DWM thumbnails, Snapshot mode updates only periodically.";
        ModeButton.Content="MODE: "+(OverviewMode=="CHARACTERS"?"PREVIEW":OverviewMode);
    }
    private void Mode_Click(object sender,RoutedEventArgs e)=>Tools_Click(sender,e);
    private void OverviewMode_Click(object sender,RoutedEventArgs e)
    {
        if(sender is not System.Windows.Controls.MenuItem item||item.Tag is not string mode)return;
        // Card content selection shares the same combined overview and toolbar.
        _prefs.CharacterOverviewMiningMode=mode=="MINING";
        _prefs.CharacterOverviewCombatMode=mode is "PVE" or "PVP"?mode:"";
        ApplyCombinedMode();MiningDashboardPreferencesStore.Save(_prefs);RefreshCards();
    }
    private void MuteAllClients_Click(object sender, RoutedEventArgs e)
    {
        RunningApp?.OverviewClientServices?.ToggleAllClientAudio();
        UpdateAudioButton();
    }
    private void UpdateAudioButton()
    {
        bool muted = RunningApp?.OverviewClientServices?.AllClientsMuted == true;
        foreach (var button in new[] { CompactMuteButton, VerticalMuteButton }) {
            button.Content = muted ? "UNMUTE EVE" : "MUTE EVE";
            button.Foreground = muted ? System.Windows.Media.Brushes.Gold : System.Windows.Media.Brushes.WhiteSmoke;
        }
    }
    private void LivePreview_Click(object sender, RoutedEventArgs e) => Tools_Click(sender, e);
    private void UseLivePreview_Click(object sender, RoutedEventArgs e) => SetPreviewMode(true);
    private void UseSnapshotPreview_Click(object sender, RoutedEventArgs e) => SetPreviewMode(false);
    private void SetPreviewMode(bool live)
    {
        _prefs.CharacterOverviewLivePreview = live;
        ApplyCombinedMode();
        MiningDashboardPreferencesStore.Save(_prefs);
        RefreshCards();
    }
    private void Tools_Click(object sender,RoutedEventArgs e)
    {
        if(sender is System.Windows.Controls.Button b&&b.ContextMenu is {} menu){menu.PlacementTarget=b;menu.IsOpen=true;}
    }
    private void Tile_MouseLeftButtonUp(object sender,MouseButtonEventArgs e)
    {
        if(_draggingOverview || (Keyboard.Modifiers & ModifierKeys.Alt) != 0)return;
        if(_tileReorderMode||sender is not FrameworkElement element||element.DataContext is not FleetCard card||FindVisualParent<System.Windows.Controls.Button>(e.OriginalSource as DependencyObject)!=null)return;
        RunningApp?.OverviewClientServices?.ActivateEveWindow(IntPtr.Zero,card.Character);
        UpdateActiveClient(EveCommandCenter.Interop.User32.GetForegroundWindow());
        e.Handled=true;
    }
    private static string AgeText(double seconds)
    {
        if (seconds < 60) return $"{Math.Round(seconds):0}s";
        if (seconds < 3600) return $"{Math.Floor(seconds / 60):0}m {Math.Round(seconds % 60):0}s";
        return $"{Math.Floor(seconds / 3600):0}h {Math.Floor((seconds % 3600) / 60):0}m";
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed) return;
        // Drag the control strip, not the independent card wall.
        if (_controlTile != null) {
            try { _controlTile.DragMove(); }
            catch (InvalidOperationException) { }
        } else MoveOverview();
    }

    private void OrderMode_Click(
        object sender,
        RoutedEventArgs e)
    {
        _tileReorderMode =
            !_tileReorderMode;

        _tileDragCharacter = null;

        OrderButton.Content =
            _tileReorderMode
                ? "DONE"
                : "ORDER";

        OrderButton.ToolTip =
            _tileReorderMode
                ? "Drag miner tiles left/right into the order you want, then click DONE."
                : "Click to enable tile reordering. Right-click to reset the custom order.";

        RefreshCards();
    }

    private void OrderButton_MouseRightButtonUp(
        object sender,
        MouseButtonEventArgs e)
    {
        _prefs.FleetTileOrder.Clear();

        MiningDashboardPreferencesStore.Save(
            _prefs);

        _tileDragCharacter = null;

        RefreshCards();

        e.Handled = true;
    }

    private void Tile_PreviewMouseLeftButtonDown(
        object sender,
        MouseButtonEventArgs e)
    {
        if (!_tileReorderMode ||
            sender is not FrameworkElement element ||
            element.DataContext is not FleetCard card)
        {
            return;
        }

        // Do not hijack buttons inside a card.
        if (FindVisualParent<System.Windows.Controls.Button>(
                e.OriginalSource as DependencyObject) != null)
        {
            _tileDragCharacter = null;
            return;
        }

        _tileDragStart =
            e.GetPosition(this);

        _tileDragCharacter =
            card.Character;
    }

    private void Tile_PreviewMouseMove(
        object sender,
        System.Windows.Input.MouseEventArgs e)
    {
        if (!_tileReorderMode ||
            e.LeftButton != MouseButtonState.Pressed ||
            string.IsNullOrWhiteSpace(
                _tileDragCharacter))
        {
            return;
        }

        System.Windows.Point current =
            e.GetPosition(this);

        if (Math.Abs(
                current.X -
                _tileDragStart.X) <
                SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(
                current.Y -
                _tileDragStart.Y) <
                SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        string character =
            _tileDragCharacter;

        _tileDragCharacter = null;

        var data =
            new System.Windows.DataObject(
                FleetTileDragFormat,
                character);

        System.Windows.DragDrop.DoDragDrop(
            sender as DependencyObject ??
            this,
            data,
            System.Windows.DragDropEffects.Move);
    }

    private void Tile_DragOver(
        object sender,
        System.Windows.DragEventArgs e)
    {
        e.Effects =
            _tileReorderMode &&
            e.Data.GetDataPresent(
                FleetTileDragFormat)
                ? System.Windows.DragDropEffects.Move
                : System.Windows.DragDropEffects.None;

        e.Handled = true;
    }

    private void Tile_Drop(
        object sender,
        System.Windows.DragEventArgs e)
    {
        if (!_tileReorderMode ||
            !e.Data.GetDataPresent(
                FleetTileDragFormat) ||
            sender is not FrameworkElement targetElement ||
            targetElement.DataContext is not FleetCard targetCard)
        {
            return;
        }

        string? sourceCharacter =
            e.Data.GetData(
                FleetTileDragFormat)
                as string;

        if (string.IsNullOrWhiteSpace(
                sourceCharacter) ||
            string.Equals(
                sourceCharacter,
                targetCard.Character,
                StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        bool placeAfter =
            _prefs.FleetOverviewVertical
                ? e.GetPosition(targetElement).Y > targetElement.ActualHeight / 2.0
                : e.GetPosition(targetElement).X > targetElement.ActualWidth / 2.0;

        PersistFleetTileMove(
            sourceCharacter,
            targetCard.Character,
            placeAfter);

        e.Handled = true;
    }

    private void PersistFleetTileMove(
        string sourceCharacter,
        string targetCharacter,
        bool placeAfter)
    {
        if (MinerItems.ItemsSource is not
            IEnumerable<FleetCard> visibleCards)
        {
            return;
        }

        var visible =
            visibleCards
                .Select(
                    card => card.Character)
                .Where(
                    name =>
                        !string.IsNullOrWhiteSpace(name))
                .Distinct(
                    StringComparer.OrdinalIgnoreCase)
                .ToList();

        if (!visible.Contains(
                sourceCharacter,
                StringComparer.OrdinalIgnoreCase) ||
            !visible.Contains(
                targetCharacter,
                StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        visible.RemoveAll(
            name =>
                string.Equals(
                    name,
                    sourceCharacter,
                    StringComparison.OrdinalIgnoreCase));

        int targetIndex =
            visible.FindIndex(
                name =>
                    string.Equals(
                        name,
                        targetCharacter,
                        StringComparison.OrdinalIgnoreCase));

        if (targetIndex < 0)
            return;

        int insertIndex =
            placeAfter
                ? targetIndex + 1
                : targetIndex;

        visible.Insert(
            Math.Clamp(
                insertIndex,
                0,
                visible.Count),
            sourceCharacter);

        // Preserve saved pilots that are temporarily absent, after the visible
        // fleet's newly-arranged order.
        var absentSaved =
            (_prefs.FleetTileOrder ?? new List<string>())
                .Where(
                    saved =>
                        !visible.Contains(
                            saved,
                            StringComparer.OrdinalIgnoreCase))
                .Distinct(
                    StringComparer.OrdinalIgnoreCase)
                .ToList();

        _prefs.FleetTileOrder =
            visible
                .Concat(absentSaved)
                .ToList();

        MiningDashboardPreferencesStore.Save(
            _prefs);

        RefreshCards();
    }

    private static T? FindVisualParent<T>(
        DependencyObject? child)
        where T : DependencyObject
    {
        DependencyObject? current =
            child;

        while (current != null)
        {
            if (current is T match)
                return match;

            current =
                System.Windows.Media.VisualTreeHelper
                    .GetParent(current);
        }

        return null;
    }
    private void AlarmToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button button ||
            button.Tag is not string character ||
            string.IsNullOrWhiteSpace(character))
            return;

        if (_pilotIntel.TryGetValue(
                character,
                out EveMiningShipIntel? intel) &&
            intel.IsOrca)
        {
            // DRONE is a bright indicator only. Orca alarm suppression is
            // automatic and is not changed by clicking the badge.
            return;
        }

        bool currentlyMuted =
            _watchdog.IsCharacterAlarmMuted(character);

        _watchdog.SetCharacterAlarmMuted(
            character,
            !currentlyMuted);

        RefreshCards();
    }

    private string GetOrcaBoostMode(
        string character)
    {
        if (_prefs.OrcaShieldBoostModes.TryGetValue(
                character,
                out string? mode))
        {
            string normalized =
                (mode ?? "")
                    .Trim()
                    .ToUpperInvariant();

            if (normalized is
                "HARM" or
                "EXT" or
                "BOTH")
                return normalized;
        }

        return "OFF";
    }

    private void OrcaBoostToggle_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button button ||
            button.Tag is not string character ||
            string.IsNullOrWhiteSpace(character))
            return;

        if (!_pilotIntel.TryGetValue(
                character,
                out EveMiningShipIntel? intel) ||
            !intel.IsOrca)
            return;

        string next =
            GetOrcaBoostMode(
                character) switch
            {
                "OFF" => "HARM",
                "HARM" => "EXT",
                "EXT" => "BOTH",
                _ => "OFF"
            };

        if (next == "OFF")
        {
            _prefs.OrcaShieldBoostModes.Remove(
                character);
        }
        else
        {
            _prefs.OrcaShieldBoostModes[character] =
                next;
        }

        MiningDashboardPreferencesStore.Save(
            _prefs);

        RefreshCards();
    }
    private void OpenMiningCommandCenter_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (System.Windows.Application.Current is EveCommandCenter.App app)
            app.ShowMiningCommandCenter();
    }

    private void OpenPilotCommandCenter_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (System.Windows.Application.Current is EveCommandCenter.App app)
            app.ShowPilotCommandCenter();
    }

    private void UpdateAccess()
    {
        // Secondary tools now live under TOOLS and the full Command Center.
        MinWidth = _prefs.FleetOverviewVertical ? 260 : OverviewMode == "CHARACTERS" ? 300 : 620;
        if (Width < MinWidth) Width = MinWidth;
    }

    private void OpenCommandCenter_Click(object sender, RoutedEventArgs e) =>
        (System.Windows.Application.Current as App)?.ShowCommandCenter();

    private void OpenPreviewSettings_Click(object sender, RoutedEventArgs e) => (System.Windows.Application.Current as App)?.ShowGeneralSettings();

    private void OpenClientSettings_Click(object sender, RoutedEventArgs e) => (System.Windows.Application.Current as App)?.OpenCommandCenterModule("setup");

    private void OpenMoonReport_Click(object sender, RoutedEventArgs e) => BackgroundOperations.Current.OpenMoons();
    private void OpenOmega_Click(object sender, RoutedEventArgs e) => BackgroundOperations.Current.OpenOmega();
    private void OpenIndustry_Click(object sender, RoutedEventArgs e) => BackgroundOperations.Current.OpenIndustry();
    private void OpenPlanetary_Click(object sender, RoutedEventArgs e) => BackgroundOperations.Current.OpenPlanetary();
    private void OpenContracts_Click(object sender, RoutedEventArgs e) => BackgroundOperations.Current.OpenContracts();

    private void OpenCloudBackup_Click(
        object sender,
        RoutedEventArgs e)
    {
        (System.Windows.Application.Current as App)?.OpenCommandCenterModule("cloud");
    }
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    internal static string FormatWaste(long residueUnits, double minedUnits) =>
        minedUnits > 0 ? $"W: {residueUnits * 100.0 / minedUnits:0.0}%" : "W: --";

    private sealed class FleetCard : System.ComponentModel.INotifyPropertyChanged
    {
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        private static readonly System.Reflection.PropertyInfo[] Fields=typeof(FleetCard).GetProperties();
        public void UpdateFrom(FleetCard next) {
            // Compare before changing inputs, so computed labels also receive notifications.
            var changed = Fields.Where(field => !Equals(field.GetValue(this), field.GetValue(next))).ToArray();
            foreach (var field in changed.Where(field => field.CanWrite))
                field.SetValue(this, field.GetValue(next));
            foreach (var field in changed)
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(field.Name));
        }
        public IntPtr SourceHwnd {get;set;}
        public Visibility CombatVisibility {get;set;}=Visibility.Collapsed;
        public string CombatOut {get;set;}="";
        public string CombatIn {get;set;}="";
        public string CombatSummary {get;set;}="";
        public string CombatDetail {get;set;}="";
        public string CombatNotice {get;set;}="";
        public string CombatHint {get;set;}="";
        public string CombatToolTip {get;set;}="";
        public bool LivePreview {get;set;}
        public bool CanSwitch {get;set;}
        public double CardMinHeight {get;set;}=174;
        public Thickness CardPadding {get;set;} = new(8,6,8,6);
        public Thickness CardMargin {get;set;} = new(0,0,6,6);
        public double PreviewHeight {get;set;}=115;
        public Visibility DetailedMiningVisibility {get;set;} = Visibility.Visible;
        public Visibility CompactMiningVisibility {get;set;} = Visibility.Collapsed;
        public bool IsActive {get;set;}
        public void SetActive(bool active)
        {
            if (IsActive == active) return;
            IsActive = active;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsActive)));
        }
        public Visibility MiningVisibility { get; set; } = Visibility.Visible;
        public Visibility PreviewVisibility { get; set; } = Visibility.Collapsed;
        public System.Windows.Media.ImageSource? Preview { get; set; }
        public string PreviewNote { get; set; }="";
        public Visibility RockVisibility { get; set; }
        public string Rock1Text { get; set; } = "";
        public string Rock2Text { get; set; } = "";
        public string Rock1Note { get; set; } = "";
        public string Rock2Note { get; set; } = "";
        public double Rock1Percent { get; set; }
        public double Rock2Percent { get; set; }
        public double CardWidth { get; set; } = 170;
        public string Character { get; set; } = "";
        public string PortraitUrl { get; set; } = "";
        public System.Windows.Media.ImageSource? Portrait { get; set; }
        public string ShipText { get; set; } = "";
        public string ShipToolTip { get; set; } = "";
        public string SystemText { get; set; } = "";
        public bool SystemTransitionActive { get; set; }
        public string PreviewTelemetryText { get; set; } = "";
        public string PreviewFpsText { get; set; } = "";
        public int AlertCount { get; set; }
        public bool AlertPending { get; set; }
        public bool AlertActive { get; set; }
        public string AlertSeverity { get; set; } = "";
        public string AlertBadgeText { get; set; } = "";
        public string Ore { get; set; } = "";
        public string BaseText { get; set; } = "";
        public string ActualText { get; set; } = "";
        public long ResidueUnits { get; set; }
        public double MinedUnits { get; set; }
        public string ResidueText => FormatWaste(ResidueUnits, MinedUnits);
        public string ResidueToolTip => $"{ResidueUnits:N0} logged residue units / {MinedUnits:N0} collected ore units today x 100. " +
            "Includes critical bonus ore in the mined total. Unit-based ratio, not volume; mixing ore types can affect comparisons. " +
            "Mining day resets at 04:00 local. No percentage is available until collected ore is logged.";
        public string CritText { get; set; } = "";
        public string CritM3Text { get; set; } = "";

        public bool CritPulse { get; set; }
        public string ValueText { get; set; } = "";
        public string BuybackText { get; set; } = "";
        public bool AlarmMuted { get; set; }
        public bool AlarmEnabled { get; set; } = true;
        public string AlarmButtonText { get; set; } = "";
        public string AlarmToolTip { get; set; } = "";
        public string Status { get; set; } = "";
        public string StatusText { get; set; } = "";
        public string StatusToolTip { get; set; } = "";
        public string LaserText { get; set; } = "";
        public string LaserPrimaryText { get; set; } = "";
        public string LaserPrimaryCrystal { get; set; } = "";
        public string LaserSecondaryText { get; set; } = "";
        public string LaserSecondaryCrystal { get; set; } = "";
        public string LaserToolTip { get; set; } = "";
        public IReadOnlyList<MiningStatusRings.Row> StatusRings { get; set; } = Array.Empty<MiningStatusRings.Row>();
        public Visibility HoldVisibility { get; set; } = Visibility.Collapsed;
        public IReadOnlyList<MiningHoldSnapshots.Row> HoldRows { get; set; } = Array.Empty<MiningHoldSnapshots.Row>();
        public IReadOnlyList<MiningHoldSnapshots.Row> MainHoldRows => HoldRows;
        public IReadOnlyList<MiningHoldSnapshots.Row> FleetHoldRows => HoldRows.Where(r => r.Label == "Fleet").ToArray();
        public Visibility CompactClassicVisibility { get; set; } = Visibility.Collapsed;
        public Visibility RingsVisibility { get; set; } = Visibility.Collapsed;
        public Visibility LaserFallbackVisibility { get; set; } = Visibility.Visible;
        public string EhpText { get; set; } = "";
        public string EhpToolTip { get; set; } = "";
        public bool IsDroneMining { get; set; }
        public string BoostMode { get; set; } = "OFF";
        public string BoostButtonText { get; set; } = "";
        public string BoostToolTip { get; set; } = "";
        public string OreToolTip { get; set; } = "";
        public string BaseToolTip { get; set; } = "";
        public string RealToolTip { get; set; } = "";
        public string ProfitToolTip { get; set; } = "";
        public string IskPerHourText { get; set; } = "";
        public string IskPerHourToolTip { get; set; } = "";
        public string BuybackToolTip { get; set; } = "";
        public string CritToolTip { get; set; } = "";
    }
}
