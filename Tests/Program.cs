using System.IO;
using System.Text.Json;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using EveCommandCenter.Models;
using EveCommandCenter.Services;
using EveCommandCenter.Views;

internal static partial class Program
{
    private static int _checks;
    private static void Check(bool passed, string name)
    {
        if (!passed) throw new Exception(name);
        _checks++;
        Console.WriteLine("PASS " + name);
    }
    private static ContractRow Row(decimal price = 900, long id = 1, long location = ContractService.JoppayaStationId, string name = "Joppaya IX - Moon 9 - Ardishapur Family Bureau") => new()
    {
        Contract = new() { Id = id, Price = price, Type = "item_exchange", LocationId = location, Expires = DateTimeOffset.UtcNow.AddDays(3), Title = "Ore delivery https://janice.e-351.com/a/test" },
        Issuer = "Example Miner", Location = name, CorporationId = 42, JaniceUrl = "https://janice.e-351.com/a/test"
    };

    [STAThread]
    private static void Main(string[] args)
    {
        CheckRtssProfiles();
        if (args.FirstOrDefault() == "--audit-rtss") return;
        if (args.FirstOrDefault() == "--audit-legacy-cleanup")
        {
            var cleanupApp = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            CheckRetiredPreviewSettings(args.Length > 1 ? args[1] : null);
            return;
        }
        if (args.FirstOrDefault() == "--replay-mining-streams")
        {
            ReplayMiningStreams(args[1], args.Length > 2 ? args[2] : "*.txt");
            return;
        }
        if (args.FirstOrDefault() == "--check-mining-streams")
        {
            CheckMiningStreamCadences();
            return;
        }
        if (args.FirstOrDefault() == "--audit-ore-market-live")
        {
            using var source = new OreStashSource(new EveSsoService());
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var book = source.BookAsync(62454, timeout.Token).GetAwaiter().GetResult();
            Check(book.TypeId == 62454 && book.Buy is > 0 && book.Sell is > 0 && book.ExpiresUtc > DateTimeOffset.UtcNow.AddMinutes(-5),
                "Live Jita ore order book supplies both sides and provider cache expiry");
            var types = source.OreTypesAsync(new[] { 45492 }, timeout.Token).GetAwaiter().GetResult();
            Check(types[45492].MarketTypeId == 62454 && types[45492].MarketName == "Compressed Bitumens",
                "Live authoritative ore catalogue verifies raw Bitumens against modern Compressed Bitumens"); return;
        }
        if (args.FirstOrDefault() == "--audit-ore-stash")
        {
            var fixtureApp = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            CheckOreStash(args.Length > 1 ? args[1] : null);
            Console.WriteLine($"{_checks} ore stash checks passed."); return;
        }
        if (args.FirstOrDefault() == "--audit-janice-live")
        {
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            foreach (string code in new[] { "2coDfZ", "4S2IIm", "RJyPSQ" })
            {
                var snapshot = JaniceAppraisalClient.LoadAsync("https://janice.e-351.com/a/" + code, cancellation.Token).GetAwaiter().GetResult();
                Check(snapshot.Code == code && snapshot.Items.Count == (code == "RJyPSQ" ? 2 : 7) && !JaniceProfitability.Calculate(snapshot, new()).MeetsLimit,
                    "Live public Janice client loads and evaluates " + code);
            }
            return;
        }
        if (args.FirstOrDefault() == "--audit-janice")
        {
            var fixtureApp = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            CheckJaniceProfitability(args.Length > 1 ? args[1] : null);
            Console.WriteLine($"{_checks} Janice profitability checks passed."); return;
        }
        if (args.FirstOrDefault() == "--audit-craft-prices-live")
        {
            string folder=Path.Combine(Path.GetTempPath(),"ecc-price-smoke-"+Guid.NewGuid().ToString("N"));
            try
            {
                Task.Run(async()=>
                {
                    using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(60));
                    var service=new IndustryService(new EveSsoService(),folder);
                    var result=await service.RefreshCraftPricesAsync(new[]{34,35},"Jita","Jita",timeout.Token);
                    Check(result.Failed==0 && result.ReferenceError=="" && result.Updated==2,"Live public ESI returns complete material quotes and industry reference data");
                    Check(service.State.CraftPricing.Systems["JITA"]==30000142 && service.State.CraftPricing.Quotes["Jita:34"].Sell>0,
                        "Live name resolution and Jita-station pricing match the configured manufacturing system");
                }).GetAwaiter().GetResult();
            }
            finally {if(Directory.Exists(folder))Directory.Delete(folder,true);}
            return;
        }
        if (args.FirstOrDefault() == "--audit-crafting")
        {
            var appFixture = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            string folder = Path.Combine(Path.GetTempPath(), "ecc-craft-audit-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try { WorkspaceLayout.PreferencePath=Path.Combine(folder,"ui-layout.json"); CheckCraftSuggestions(folder,args.ElementAtOrDefault(1)); CheckSellerRefresh(folder,args.ElementAtOrDefault(1)); }
            finally { Directory.Delete(folder,true); }
            Console.WriteLine($"{_checks} craft and seller checks passed.");
            return;
        }
        if (args.FirstOrDefault() == "--audit-market-tabs")
        {
            var appFixture = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var market = new MarketOrdersWindow();
            Check(market.WorkspaceTabs.Items.Count == 3,
                "Market, Seller and Abyssal workspaces live in one Market window");
            market.OpenSellerTab();
            Check(market.WorkspaceTabs.SelectedIndex == 1 &&
                  market.SellerPanelHost.Content is SellerDashboardWindow,
                "Seller tab embeds dashboard without creating a seller popup");
            market.OpenAbyssalTab();
            Check(market.WorkspaceTabs.SelectedIndex == 2 &&
                  market.AbyssalPanelHost.Content is AbyssalWatchWindow,
                "Abyssal tab embeds hunter without creating another window");
            Check(System.Windows.Application.Current.Windows.Cast<Window>().Count() == 1,
                "Tab switching does not spawn multiple top-level windows");
            market.Close();
            Console.WriteLine($"{_checks} integrated market workspace checks passed.");
            return;
        }
        if (args.FirstOrDefault() == "--audit-esi")
        {
            CheckEsiQueue().GetAwaiter().GetResult();
            Console.WriteLine($"{_checks} ESI queue checks passed."); return;
        }
        if (args.FirstOrDefault() == "--audit-mining-holds")
        {
            var miningApp = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            CheckMiningHolds(args.Length > 1 ? args[1] : null);
            Console.WriteLine($"{_checks} mining hold checks passed."); return;
        }
        if (args.FirstOrDefault() == "--audit-job-history")
        {
            var fixtureApp = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            CheckJobHistory(args.Length > 1 ? args[1] : null);
            Console.WriteLine($"{_checks} job-history checks passed."); return;
        }
        if (args.FirstOrDefault() == "--audit-production-progress")
        {
            var fixtureApp = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            CheckProductionProgress(args.Length > 1 ? args[1] : null);
            Console.WriteLine($"{_checks} production progress checks passed."); return;
        }
        if (args.FirstOrDefault() == "--audit-production-dashboard")
        {
            var fixtureApp = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            CheckProductionDashboard(args.Length > 1 ? args[1] : null);
            Console.WriteLine($"{_checks} production dashboard checks passed."); return;
        }
        if (args.FirstOrDefault() == "--check-cloud-backup")
        {
            CheckCloudBackupPortable(); CheckCloudHistoryAudit(); CheckVerifiedCloudBackup();
            Console.WriteLine($"{_checks} backup checks passed."); return;
        }
        if (args.FirstOrDefault() == "--audit-expenses")
        {
            var appFixture = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            string folder = Path.Combine(Path.GetTempPath(), "ecc-expense-audit-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(folder);
            try { WorkspaceLayout.PreferencePath = Path.Combine(folder, "ui-layout.json"); CheckExpenseAllocations(folder, args[1]); }
            finally { Directory.Delete(folder, true); }
            return;
        }
        if (args.FirstOrDefault() == "--audit-sync")
        {
            var appFixture = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            string folder = Path.Combine(Path.GetTempPath(), "ecc-sync-audit-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try { WorkspaceLayout.PreferencePath = Path.Combine(folder, "ui-layout.json"); CheckPilotSync(folder, args[1]); }
            finally { Directory.Delete(folder, true); }
            return;
        }
        if (args.FirstOrDefault() == "--audit-workspace")
        {
            var appFixture = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            CheckIndustryWorkspace(args[1]); return;
        }
        if(args.FirstOrDefault() == "--audit-controls") {
            var appFixture = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var overview = CheckCharacterOverview();
            overview.ShowControlTile();
            var tile = typeof(MiningFleetOverviewWindow).GetField("_controlTile",
                System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)!.GetValue(overview);
            Check(tile is Window strip && strip.IsVisible && overview.IsVisible &&
                  strip.Title == "EVE Command Center Control",
                "Overview opens a dedicated persistent control strip beside its preview wall");
            CheckControlStripRecovery(overview, (Window)tile!);
            Check(MiningFleetOverviewWindow.IsControlStripDragGesture(
                      System.Windows.Input.ModifierKeys.Alt,
                      System.Windows.Input.MouseButtonState.Pressed) &&
                  !MiningFleetOverviewWindow.IsControlStripDragGesture(
                      System.Windows.Input.ModifierKeys.None,
                      System.Windows.Input.MouseButtonState.Pressed),
                "Alt + left drag is recognized for moving the separate control strip");
            var controlBorder = (Border)((Window)tile!).Content;
            Check(controlBorder.Padding.Top == controlBorder.Padding.Bottom &&
                  controlBorder.Padding.Top >= 4 &&
                  ((Window)tile!).ResizeMode == ResizeMode.NoResize,
                "Control strip remains auto-sized with equal top and bottom padding");
            var clock = (TextBlock)overview.FindName("UpdatedText");
            var controlRight = (Grid)clock.Parent;
            Check(controlRight.ColumnDefinitions.Count == 3 &&
                  Grid.GetColumn(clock) == 1 &&
                  controlRight.Children.OfType<Button>().Any(button =>
                      Equals(button.Content, "X") && Grid.GetColumn(button) == 2),
                "Version, EVE and local time occupy the right column immediately before X");
            var titleRow = (WrapPanel)((Grid)overview.FindName("OverviewHeader")).Children
                .OfType<WrapPanel>().Single(p => Grid.GetColumn(p) == 0);
            Check(titleRow.ItemHeight == 25,
                "Title, LIVE and PLEX information use a centred common control height");
            var wallGrid = (Grid)((Border)overview.Content).Child;
            Check(!wallGrid.Children.Contains((UIElement)overview.FindName("OverviewHeader")) &&
                  wallGrid.RowDefinitions[0].Height.Value == 0,
                "Preview wall owns only cards and reserves no header row");
            var stripWidth = ((Window)tile!).Width;
            Check(ReferenceEquals(controlBorder.Child, overview.FindName("OverviewHeader")),
                "Original complete control toolbar is restored without a compact capsule");
            var barHeader = (Grid)overview.FindName("OverviewHeader");
            var compactActions = (Panel)overview.FindName("CompactActions");
            Check(barHeader.ColumnDefinitions[0].Width.IsAuto &&
                  barHeader.ColumnDefinitions[1].Width.IsStar &&
                  overview.FindName("FullActions")==null && compactActions is StackPanel,
                "Full control bar gives its buttons remaining width and never wraps them into another row");
            Check(((ScrollViewer)controlRight.Children.OfType<ScrollViewer>().Single()).HorizontalContentAlignment ==
                  System.Windows.HorizontalAlignment.Right &&
                  controlBorder.Padding.Left == 6 && controlBorder.Padding.Top == 4,
                "Single-line controls align beside version and clocks with compact balanced padding");
            Check(controlRight.Children.OfType<ScrollViewer>().Any(scroll =>
                  scroll.HorizontalScrollBarVisibility == ScrollBarVisibility.Auto &&
                  scroll.Content is Grid buttonsHost &&
                  buttonsHost.Children.Contains(compactActions)),
                "All buttons remain accessible by horizontal scrolling on narrower monitors");
            Check(stripWidth >= Math.Min(2080, SystemParameters.WorkArea.Width - 14),
                "Full control bar expands to the available monitor width");
            typeof(MiningFleetOverviewWindow).GetMethod("RefreshCards",
                System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)!.Invoke(overview,null);
            Check(Math.Abs(((Window)tile!).Width - stripWidth) < 0.01,
                "Auto-fitting and refreshing preview cards never resize the control strip");
            var controlPrefs = (MiningDashboardPreferences)typeof(MiningFleetOverviewWindow)
                .GetField("_prefs", System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)!
                .GetValue(overview)!;
            bool initialVertical = controlPrefs.FleetOverviewVertical;
            controlPrefs.FleetOverviewVertical = true;
            typeof(MiningFleetOverviewWindow).GetMethod("ApplyOrientation",
                System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)!.Invoke(overview,null);
            Check(((FrameworkElement)overview.FindName("OverviewHeader")).Visibility == Visibility.Visible &&
                  ((FrameworkElement)overview.FindName("VerticalHeader")).Visibility == Visibility.Collapsed &&
                  ((Grid)((Border)overview.Content).Child).RowDefinitions[0].Height.Value == 0,
                "Vertical preview wall keeps the restored full toolbar visible independently");
            controlPrefs.FleetOverviewVertical = initialVertical;
            typeof(MiningFleetOverviewWindow).GetMethod("ApplyOrientation",
                System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)!.Invoke(overview,null);
            var plex = (TextBlock)overview.FindName("PlexSellText");
            var today = (TextBlock)overview.FindName("FleetTodayProfit");
            Check(ReferenceEquals(plex.Parent, today.Parent),
                "Today's ISK stays in the same horizontal PLEX information row");
            var contractsBadge = (Border)overview.FindName("PendingContractsBadge");
            var sampleNow = new DateTimeOffset(2026, 10, 22, 11, 0, 0, TimeSpan.Zero);
            var contractState = new ContractState {
                CorporationId = 2001, LastRefreshUtc = sampleNow,
                Rows = new() { new ContractRow {
                    CorporationId = 2001,
                    Contract = new CorporationContract {
                        Id = 1001, AssigneeId = 2001, Status = "outstanding",
                        Expires = sampleNow.AddDays(1)
                    }
                } }
            };
            Check(contractsBadge.Visibility == Visibility.Collapsed,
                "Contract warning starts hidden before an ESI observation");
            overview.UpdatePendingContractsBadge(contractState, sampleNow);
            Check(contractsBadge.Visibility == Visibility.Visible &&
                  contractsBadge.ToolTip?.ToString()?.Contains("1 corporation contract awaiting acceptance") == true,
                "Inline overview shows a yellow contract badge for outstanding acceptance");
            contractState.Rows[0].Contract.Status = "in_progress";
            overview.UpdatePendingContractsBadge(contractState, sampleNow);
            Check(contractsBadge.Visibility == Visibility.Collapsed,
                "Accepting a contract hides the inline contract warning");
            // Leave the fixture active so --audit-controls renders the actual yellow badge.
            contractState.Rows[0].Contract.Status = "outstanding";
            overview.UpdatePendingContractsBadge(contractState, sampleNow);
            Check(today.Visibility == Visibility.Visible && today.Text.StartsWith("TODAY AVG ~") &&
                  today.Text.Contains(" ISK") && today.Text.Length <= 28,
                "CCP-average daily ISK total is visible beside PLEX");
            Check(((Panel)overview.FindName("CompactActions")).Children.OfType<Button>()
                .Any(b => Equals(b.Content, "SETTINGS")),
                "Original overview settings button remains attached to header");
            var compactAlarms=(Button)overview.FindName("CompactAllAlarmsButton");
            Check(compactAlarms.Parent == overview.FindName("CompactActions"),
                  "Combined toolbar retains its bulk mining alarm control");
            var flags=System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance;
            var alertWatchdog=(MiningIdleWatchdogService)typeof(MiningFleetOverviewWindow)
                .GetField("_watchdog",flags)!.GetValue(overview)!;
            var alarmPilots=(string[])typeof(MiningFleetOverviewWindow)
                .GetMethod("AlarmControlCharacters",flags)!.Invoke(overview,null)!;
            Check(alarmPilots.Length>0,
                "Bulk alarm fixture has at least one active non-Orca miner");
            // Simulate state changes without invoking the persistence-writing Click
            // event; the real buttons bind to the existing ToggleAllAlarms handler.
            alertWatchdog.SetCharacterAlarmsMuted(alarmPilots,true,save:false);
            typeof(MiningFleetOverviewWindow).GetMethod("RefreshCards",flags)!.Invoke(overview,null);
            Check(Equals(compactAlarms.Content,"ALL ALARMS ON"),
                  "Bulk alarm button offers re-enabling after the fleet is muted");
            alertWatchdog.SetCharacterAlarmsMuted(alarmPilots,false,save:false);
            typeof(MiningFleetOverviewWindow).GetMethod("RefreshCards",flags)!.Invoke(overview,null);
            Check(Equals(compactAlarms.Content,"ALL ALARMS OFF"),
                  "Bulk alarm button offers suppression when miners are unmuted");
            // Render the control strip itself; the wall is separately renderable via --audit-ui.
            if(args.Length > 1) Render((Window)tile!, args[1]);
            overview.Close();
            Check(!overview.IsVisible && !((Window)tile!).IsVisible,
                "Closing the preview wall also closes its control strip");
            Console.WriteLine($"{_checks} split overview toolbar checks passed."); return;
        }
        if(args.FirstOrDefault() == "--audit-active")
        {
            var appFixture = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var overview = CheckCharacterOverview();
            var cards = (ItemsControl)overview.FindName("MinerItems");
            cards.Items[0].GetType().GetProperty("IsActive")!.SetValue(cards.Items[0], true);
            if (args.Skip(2).Contains("residue"))
            {
                foreach (var card in cards.Items)
                {
                    var type = card.GetType();
                    type.GetProperty("DetailedMiningVisibility")!.SetValue(card, Visibility.Visible);
                    type.GetProperty("MiningVisibility")!.SetValue(card, Visibility.Visible);
                    type.GetProperty("PreviewVisibility")!.SetValue(card, Visibility.Collapsed);
                    type.GetProperty("CombatVisibility")!.SetValue(card, Visibility.Collapsed);
                    type.GetProperty("ResidueUnits")!.SetValue(card, 123456L);
                    type.GetProperty("MinedUnits")!.SetValue(card, 1000000.0);
                    type.GetProperty("CritText")!.SetValue(card, "342/3800 (9.0%)");
                }
                overview.Width = 740; overview.Height = 240;
            }
            Render(overview,args[1]); overview.Close(); return;
        }
        if(args.FirstOrDefault() == "--audit-moon-periods")
        {
            var appFixture = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var shell = new MoonReportWindow {Width=1250,Height=900,WindowState=WindowState.Normal};
            BackgroundOperations.Stop();
            var tabs=(TabControl)shell.FindName("MoonTabs");
            tabs.SelectedItem=tabs.Items.OfType<TabItem>().Single(t=>t.Header?.ToString()=="REPORTING");
            var periods=new[] {new MoonPeriodReportView {Label="October 2026",MinedM3=1909000000,LostM3=950000000,MinedText="1,909.0M m3",LostText="950.0M m3",EfficiencyText="66.8%",PullCount=84,JackpotCount=11,
                Fields=new[] {new MoonAuditView {MoonName="Raren VIII - Moon 9",StructureName="Cheese and Quackers",Fractured="18 Oct 2026 12:00",Expired="20 Oct 2026 12:00",ExpiredUtc=DateTimeOffset.UtcNow,TotalMined="34.34M m3",TotalLeft="3.81M m3",Outcome="ORE LEFT"},
                    new MoonAuditView {MoonName="Mazith VI - Moon 10",Fractured="20 Oct 2026 18:00",Expired="-",TotalMined="12.6M m3",TotalLeft="Unknown"}}}};
            var grid=(DataGrid)shell.FindName("PeriodGrid");grid.ItemsSource=periods;grid.SelectedIndex=0;
            Render(shell,args[1]);
            IEnumerable<DependencyObject> Walk(DependencyObject node) { yield return node; for(int i=0;i<System.Windows.Media.VisualTreeHelper.GetChildrenCount(node);i++) foreach(var child in Walk(System.Windows.Media.VisualTreeHelper.GetChild(node,i))) yield return child; }
            var detail=Walk(grid).OfType<DataGrid>().First(g=>g!=grid);
            Check(detail.Columns.All(c=>c.ActualWidth>=140),"Expanded moon report columns retain readable widths at 1250 pixels");
            shell.Close();BackgroundOperations.Stop();return;
        }
        if(args.FirstOrDefault() == "--audit-refuelling")
        {
            var appFixture = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var shell = new MoonReportWindow { Width=1600, Height=850, WindowState=WindowState.Normal };
            BackgroundOperations.Stop();
            var tabs = (TabControl)shell.FindName("MoonTabs");
            tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(t=>t.Header?.ToString()=="REFUELLING");
            ((DataGrid)shell.FindName("RefuelPlanGrid")).ItemsSource = new[] {
                new FuelAlignmentRow(1,"North refinery","20 Jan 2027 12:00 UTC","~5.00/h","+12,000 blocks | 21,600 total","Time-based estimate"),
                new FuelAlignmentRow(2,"South refinery","20 Jan 2027 12:00 UTC","Unavailable","Unknown","Fresh ESI fuel-bay snapshot required") };
            Render(shell,args[1]);
            shell.Close(); BackgroundOperations.Stop(); return;
        }
        if(args.FirstOrDefault() == "--audit-drills")
        {
            var appFixture = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var shell = new MoonReportWindow { Width=1800, Height=900, WindowState=WindowState.Normal };
            ((TabControl)shell.FindName("MoonTabs")).SelectedItem = shell.FindName("DrillScheduleTab");
            var now = DateTimeOffset.UtcNow;
            ((DataGrid)shell.FindName("DrillGrid")).ItemsSource = new[] {
                new MoonDrillRow(1,"Raren","Raren VI - Moon 3","North refinery","NOT SET","online",null,null,"-","-","-"),
                new MoonDrillRow(2,"Raren","Raren VI - Moon 9","South refinery","RUNNING","online",now.AddDays(-2),now.AddDays(5),"7d 0h 0m","2d 0h 0m","5d 0h 0m"),
                new MoonDrillRow(3,"Raren","Raren VII - Moon 5","East refinery","READY TO FRACTURE","online",now.AddDays(-7),now,"7d 0h 0m","7d 0h 0m","0d 0h 0m") };
            ((TextBlock)shell.FindName("DrillSummary")).Text="3 drills | 1 not set | 1 running | 1 ready";
            Render(shell,args[1]); shell.Close(); BackgroundOperations.Stop(); return;
        }
        if(args.FirstOrDefault() == "--audit-landing")
        {
            var appFixture = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var shell = new CommandCenterWindow(live:false) { Width=1920, Height=1020, WindowState=WindowState.Normal };
            ((ItemsControl)shell.FindName("ServiceStatusItems")).ItemsSource = new[] {
                CommandCenterWindow.BuildServiceStatus("Moons", DateTimeOffset.UtcNow.AddMinutes(-4)),
                CommandCenterWindow.BuildServiceStatus("Industry", DateTimeOffset.UtcNow.AddHours(-2)),
                CommandCenterWindow.BuildServiceStatus("PI", null),
                CommandCenterWindow.BuildServiceStatus("Contracts", null, "Refresh delayed; retained cached data") };
            Render(shell,args[1]); shell.Close(); return;
        }
        if (args.FirstOrDefault() is "--audit-ui" or "--audit-vertical")
        {
            var uiApp=new System.Windows.Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
            var overview=CheckCharacterOverview();
            var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
            var preferences=(MiningDashboardPreferences)typeof(MiningFleetOverviewWindow).GetField("_prefs",flags)!.GetValue(overview)!;
            preferences.CharacterOverviewMiningMode=true;
            typeof(MiningFleetOverviewWindow).GetMethod("ApplyCombinedMode",flags)!.Invoke(overview,null);
            typeof(MiningFleetOverviewWindow).GetMethod("RefreshCards",flags)!.Invoke(overview,null);
            Check(((TextBlock)overview.FindName("FleetTodayProfit")).Visibility==Visibility.Visible,"Fleet mining value is visible beside PLEX in the mining header");
            if(args[0] == "--audit-vertical")
            {
                preferences.FleetOverviewAutoFit = true;
                preferences.FleetOverviewVertical = true;
                preferences.CharacterOverviewMiningMode = true;
                typeof(MiningFleetOverviewWindow).GetMethod("ApplyCombinedMode",flags)!.Invoke(overview,null);
                typeof(MiningFleetOverviewWindow).GetMethod("ApplyOrientation",flags)!.Invoke(overview,null);
                typeof(MiningFleetOverviewWindow).GetMethod("RefreshCards",flags)!.Invoke(overview,null);
            }
            // Render the actual cards-only wall after the controls have detached.
            overview.ShowControlTile();
            Check(((Grid)((Border)overview.Content).Child).RowDefinitions[0].Height.Value == 0,
                "The screenshot fixture has no header row in the preview wall");
            Render(overview,args[1]);overview.Close();return;
        }
        if (args.FirstOrDefault() == "--native-preview") { CheckNativeOverviewPreview(args.Skip(1).FirstOrDefault()); return; }
        if (args.FirstOrDefault() == "--inspect-fit")
        {
            var sso = new EveSsoService();
            foreach (var pilot in sso.LoadPilotsAsync().GetAwaiter().GetResult().Where(p => args.Skip(1).Contains(p.CharacterName)))
            {
                var fit = sso.GetInventoryAsync(pilot).GetAwaiter().GetResult();
                Console.WriteLine(pilot.CharacterName + " low slots: " + string.Join(", ", fit.CurrentShipModules.Where(m => m.Slot.StartsWith("Low")).Select(m => m.Name)));
                Console.WriteLine("Unboosted: " + fit.CurrentFitStats.OmniEhp + "; 19.7% shield bursts: " + fit.CurrentFitStats.ApplyShieldCommandBoost(19.7, 19.7).OmniEhp);
            }
            return;
        }
        if (args.FirstOrDefault() == "--inspect-access")
        {
            var sso = new EveSsoService();
            var access = new CorporationAccessService(sso);
            using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            access.ValidateAsync(sso.LoadPilotsAsync().GetAwaiter().GetResult(), stop.Token).GetAwaiter().GetResult();
            Console.WriteLine("Moons: " + access.MoonStatus);
            Console.WriteLine("Contracts: " + access.ContractStatus);
            return;
        }
        CheckEsiQueue().GetAwaiter().GetResult();
        Check(EveSsoService.IsShieldMindlink("ORE Mining Director Mindlink") && !EveSsoService.IsShieldMindlink("Mining Foreman Mindlink"), "ORE mindlink applies shield bonus; ordinary mining mindlink does not");
        var values = new MoonReportState { TypePrices = new() { [45490] = 1400, [45494] = 1800 }, LedgerHistory = new()
        {
            ["base"] = new() { TypeId=45490, Quantity=100, VolumeM3=1000, EstimatedIsk=1 },
            ["rich"] = new() { TypeId=45494, Quantity=100, VolumeM3=1000, EstimatedIsk=1 },
            ["missing"] = new() { TypeId=999, Quantity=100, EstimatedIsk=9999 }
        } };
        MoonReportService.RevalueLedger(values);
        Check(values.LedgerHistory["base"].EstimatedIsk == 140000 && values.LedgerHistory["rich"].EstimatedIsk == 180000, "Ledger revaluation preserves variant prices and one-to-one mined unit quantities");
        Check(values.LedgerHistory["base"].VolumeM3 == 1000 && values.LedgerHistory["missing"].EstimatedIsk == 0, "Repricing preserves raw mined volume and removes obsolete unpriced values");
        values.TypePrices[45490] = 1500; MoonReportService.RevalueLedger(values);
        Check(values.LedgerHistory["base"].EstimatedIsk == 150000, "Saved ledger entries update when current compressed quotes change");
        CheckCombatTelemetry();
        CheckPreviewStability();
        CheckAuthorizationScopes();
        CheckWindowLayouts();
        CheckMoonDrillSchedule();
        CheckProductionProgress();
        CheckJobHistory();
        var piFixture = CheckPlanetary();
        var industryFixture = CheckIndustry();
        CheckIndustryWorkspace();
        CheckSkillPlanning();
        CheckSkillPlanImport();
        CheckSkillPlanReconciliation();
        CheckOmegaBudget();
        CheckRockTracking();
        CheckNotificationCenter();
        CheckPendingContractIndicator();
        CheckMiningRates();
        CheckMiningHolds();
        CheckMiningStreamCadences();
        CheckMiningDailyActivityAccumulator();
        CheckMiningResidue();
        CheckLogMonitorSessionPruning();
        CheckMiningWatchdog();
        CheckPlanetaryProjection();
        CheckBuybackPeriods();
        CheckOperationsLedger();
        CheckMoonAlerts();

        CheckDiscordPlanetaryAlertRules();
        CheckDiscordWebhooks();
        CheckContractHistory();
        CheckFitStacking();
        CheckSaberlashFit().GetAwaiter().GetResult();
        CheckCycleAndFuel();
        CheckBuybackAnalytics();
        CheckMoonIntelligenceReports();
        CheckCloudBackupOAuthCallback();
        CheckCloudBackupLayout();
        CheckCloudBackupPortable();
        CheckVerifiedCloudBackup();
        CheckProductionDashboard();
        CheckCloudBackupLiveSqlite();
        CheckCloudHistoryAudit();
        CheckPermanentHistoricalRetention();
        CheckBuybackIndexPolicy();
        CheckFuelAlignment();
        CheckAbyssalWatch();
        CheckSellerDashboard();
        string sellerCheckFolder=Path.Combine(Path.GetTempPath(), "ecc-seller-check-" + Guid.NewGuid().ToString("N"));
        try { CheckSellerRefresh(sellerCheckFolder); }
        finally { if(Directory.Exists(sellerCheckFolder))Directory.Delete(sellerCheckFolder,true); }
        CheckReleaseMonitor().GetAwaiter().GetResult();
        CheckAccessAsync().GetAwaiter().GetResult();
        var moonSnapshot = CheckMoonRecovery();
        using var appraisal = JsonDocument.Parse("{\"pricerMarket\":{\"name\":\"Jita 4-4\"},\"immediatePrices\":{\"totalBuyPrice\":1000}}");
        var good = Row();
        ContractService.Evaluate(good, appraisal.RootElement, 90, 0.1m);
        Check(good.Passed && good.ActualBuyPercent == 90, "90% and approved station pass");
        foreach (decimal price in new[] { 950m, 1000m, 850m })
        {
            var bad = Row(price);
            ContractService.Evaluate(bad, appraisal.RootElement, 90, 0.1m);
            Check(!bad.Passed && bad.HasMismatch && bad.PriceCheck == "PRICE MISMATCH", $"{price / 10}% price marked red");
        }
        var wrong = Row(location: 60000001, name: "Wrong station");
        wrong.Contract.Title += " " + ContractService.AllowedLocations[2];
        ContractService.Evaluate(wrong, appraisal.RootElement, 90, 0.1m);
        Check(!wrong.Passed && wrong.LocationCheck == "WRONG DESTINATION", "Title cannot spoof destination");
        foreach (string name in new[] { "Raren \u2013 Ducks Migration", "Mazitah - Eagle One", "Mazitah - EagleOne" })
        {
            var structure = Row(location: 1_000_000_000_001, name: name);
            ContractService.Evaluate(structure, appraisal.RootElement, 90, 0.1m);
            Check(structure.Passed, "Approved structure exact name: " + name);
        }
        var suffix = Row(location: 1_000_000_000_001, name: "Mazitah - Eagle One EXTRA");
        ContractService.Evaluate(suffix, appraisal.RootElement, 90, 0.1m);
        Check(suffix.HasMismatch, "Partial destination match rejected");
        var eagleTwo = Row(location: 1_000_000_000_001, name: "Mazitah - EagleTwo");
        ContractService.Evaluate(eagleTwo, appraisal.RootElement, 90, 0.1m);
        Check(eagleTwo.LocationCheck == "WRONG DESTINATION", "EagleOne alias does not authorize EagleTwo");
        var unknown = Row(name: "Unresolved (60008740)");
        ContractService.Evaluate(unknown, null, 90, 0.1m, "Janice unavailable");
        Check(!unknown.Passed && !unknown.HasMismatch && unknown.ResultColor == "#FFD166", "Unverified data is amber, never green");
        var tolerance = Row(901m);
        ContractService.Evaluate(tolerance, appraisal.RootElement, 90, 0.1m);
        Check(tolerance.Passed, "1 ISK minimum tolerance accepted");
        Check(ContractService.ExtractJaniceUrl("<a href='https://janice.e-351.com/a/Ab_12'>Janice</a>") == "https://janice.e-351.com/a/Ab_12", "Janice link extraction");
        Check(ContractService.ExtractJaniceUrl("https://janice.e-351.com.evil.test/a/test") == null, "Lookalike Janice domain rejected");
        var seen = new Dictionary<long, HashSet<long>>();
        Check(ContractService.FindNew(seen, 42, new() { good }).Count == 0, "First refresh establishes baseline");
        Check(ContractService.FindNew(seen, 42, new() { good, Row(id: 2) }).Count == 1, "New contract notified once");
        var persisted = JsonSerializer.Deserialize<Dictionary<long, HashSet<long>>>(JsonSerializer.Serialize(seen))!;
        Check(ContractService.FindNew(persisted, 42, new() { good, Row(id: 2) }).Count == 0, "Seen IDs survive restart");
        Check(ContractService.FindNew(persisted, 43, new() { Row(id: 3) }).Count == 0, "Corporation baselines isolated");
        CheckRefreshAsync().GetAwaiter().GetResult();

        // The public binary must not contain any preloaded corporation moon catalogue.
        var emptyMoonDirectory = Path.Combine(Path.GetTempPath(), "ecc-private-moon-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(emptyMoonDirectory);
        try
        {
            using var privateMoons = new MoonReportService(new EveSsoService(), emptyMoonDirectory);
            Check(!privateMoons.HasImportedMoonList && privateMoons.GetSnapshot().Cards.Count == 0 && privateMoons.GetDrillSchedule().Count == 0,
                "Moon management remains empty until private CSV import");
            var row = new MoonProfile { MoonName = "Example VI - Moon 4", StructureName = "Example Private Name", SystemName = "Example", ZeolitesPercent = 70, BitumensPercent = 30, ProfileConfigured = true };
            var imported = privateMoons.ImportProfilesByNameAsync(new[] { row }).GetAwaiter().GetResult();
            Check(privateMoons.HasImportedMoonList && imported.Total == 1 && privateMoons.ExportProfiles().Count == 1,
                "Name-only CSV import enables exactly the uploaded moon");
            Check(privateMoons.GetSnapshot().Cards.Count == 1 && privateMoons.GetSnapshot().Cards[0].MoonName == "Example Private Name",
                "Imported private nickname appears in moon management");
        }
        finally { Directory.Delete(emptyMoonDirectory, true); }
        // Load XAML and render sample data without starting the app or live ESI polling.
        var app = new System.Windows.Application { ShutdownMode=ShutdownMode.OnExplicitShutdown };
        CheckJaniceProfitability();
        CheckOreStash();
        Check(
            new AppSettings().MinimizeCommandCenterOnOverviewLaunch == false,
            "Command Center defaults to keeping both windows open");
        CheckEmbeddedLifecycle();
        CheckCombinedPreviewSettingsLifecycle();
        CheckRetiredPreviewSettings();
        var landing = new CommandCenterWindow(live: false);
        Check(
            landing.FindName("LaunchOverviewButton") != null &&
            landing.FindName("CommandCenterBrandIcon") != null &&
            landing.FindName("WelcomePanel") != null &&
            landing.FindName("WelcomeTitleText") != null &&
            landing.FindName("WorkspaceArea") != null &&
            landing.FindName("WorkspaceTabStrip") != null &&
            landing.FindName("ModuleSurface") != null &&
            landing.FindName("NavDashboard") != null &&
            landing.FindName("NavMining") != null &&
            landing.FindName("NavPilots") != null &&
            landing.FindName("NavOmega") != null &&
            landing.FindName("OmegaItems") != null &&
            landing.FindName("OmegaSummaryText") != null &&
            landing.FindName("NavIndustry") != null &&
            landing.FindName("NavPlanetary") != null &&
            landing.FindName("NavMoons") != null &&
            landing.FindName("CommandCenterSetupButton") != null &&
            landing.FindName("DashboardContent") != null &&
            landing.FindName("MiningTodayText") != null &&
            landing.FindName("MiningLiveItems") != null &&
            landing.FindName("MiningLiveEmptyText") != null &&
            landing.FindName("MoonNextEmptyText") != null &&
            landing.FindName("MoonProfileIssueText") != null &&
            landing.FindName("IndustryItems") != null &&
            landing.FindName("PiItems") != null,
            "Command Center workspace host loads without live services");
        Check(CommandCenterWindow.BuildServiceStatus("test", null).Status == "NOT SYNCED", "System status distinguishes missing data");
        Check(CommandCenterWindow.BuildServiceStatus("test", DateTimeOffset.UtcNow).Status == "RECENT", "System status labels recent checks");
        Check(CommandCenterWindow.BuildServiceStatus("test", DateTimeOffset.UtcNow.AddHours(-1)).Status == "OLDER DATA", "System status marks older checks without calling them failures");
        Check(CommandCenterWindow.BuildServiceStatus("test", DateTimeOffset.UtcNow, "failed").Status == "CHECK", "System status gives errors priority over previous timestamps");
        landing.Close();
        var ledgerPrice = new TaskCompletionSource<MiningMarketQuote?>();
        var ledgerRows = new[] { new MiningAggregateRow { DayKey="2026-10-05", Character="Ledger pilot", Ore="Zeolites", Units=1000, NormalUnits=1000, Cycles=1 } };
        var ledgerWindow = new ContractsWindow(new StatTrackerService(), new AppSettings(), (_,_)=>ledgerRows, _=>ledgerPrice.Task);
        var ledgerRefresh = ledgerWindow.RenderAccountLedgerAsync();
        Check(!ledgerRefresh.IsCompleted && ((DataGrid)ledgerWindow.FindName("AccountLedgerGrid")).Items.Count > 0,
            "Account ledger shows miners immediately while price requests are pending");
        Check(((ComboBox)ledgerWindow.FindName("AccountMinerCombo")).Items.Count > 0 && !string.IsNullOrWhiteSpace(((TextBlock)ledgerWindow.FindName("AccountMinedText")).Text),
            "Pending prices do not blank ledger totals or miner grouping controls");
        ledgerWindow.Close(); ledgerPrice.SetResult(null);
        var profitWindow = new MiningDashboardWindow(new StatTrackerService(), new AppSettings());
        var waitingPrice = new TaskCompletionSource<MiningMarketQuote?>();
        var profitRefresh = profitWindow.RefreshProfitRowsAsync(new[] { new MiningAggregateRow { DayKey="2026-09-13", Character="Sample pilot", Ore="Zeolites", Units=1080, NormalUnits=1080, Cycles=2 } }, _ => waitingPrice.Task);
        Check(profitRefresh.IsCompletedSuccessfully && ((System.Collections.IEnumerable)((DataGrid)profitWindow.FindName("ProfitOreGrid")).ItemsSource).Cast<object>().Count()==1, "Profit renders mining rows without waiting for ESI prices");
        Check(((TextBlock)profitWindow.FindName("ProfitTotalMinedText")).Text == 1080d.ToString("N0") && ((TextBlock)profitWindow.FindName("ProfitMarketText")).Text == "Prices pending", "Profit preserves quantities and labels unavailable valuations");
        waitingPrice.SetException(new TimeoutException("Simulated ESI cooldown"));
        profitWindow.RefreshProfitRowsAsync(Array.Empty<MiningAggregateRow>(), _ => Task.FromResult<MiningMarketQuote?>(null));
        Check(((TextBlock)profitWindow.FindName("ProfitBuildText")).Text.StartsWith("No mining recorded"), "Profit distinguishes an empty date range from missing prices");
        profitWindow.Close();
        if(args.Length>0)
        {
            var overviewTracker=new StatTrackerService();
            var overview=new MiningFleetOverviewWindow(overviewTracker,new MiningIdleWatchdogService(overviewTracker),new MiningDashboardPreferences{FleetOverviewWidth=1800,FleetOverviewHeight=300});BackgroundOperations.Stop();
            var cardType=typeof(MiningFleetOverviewWindow).GetNestedType("FleetCard",System.Reflection.BindingFlags.NonPublic)!;
            object Card(string name){var c=Activator.CreateInstance(cardType,true)!;void Set(string p,object v)=>cardType.GetProperty(p)!.SetValue(c,v);Set("Character",name);Set("ShipText","Ship: Skiff");Set("Ore","Zeolites");Set("BaseText","44.8 m3/s");Set("ActualText","44.8 m3/s");Set("RockVisibility",Visibility.Visible);Set("Rock1Text","L1 18,420 m3 est.");Set("Rock2Text","L2 9,650 m3 est.");Set("Rock1Percent",74d);Set("Rock2Percent",39d);return c;}
            var sampleCards=new StackPanel{Orientation=Orientation.Horizontal};
            foreach(var name in new[]{"Pilot A","Pilot B"}){var view=(FrameworkElement)((ItemsControl)overview.FindName("MinerItems")).ItemTemplate.LoadContent();view.DataContext=Card(name);sampleCards.Children.Add(view);}
            Render(new Window{Content=sampleCards,Resources=overview.Resources,Background=new SolidColorBrush(Color.FromRgb(7,24,27)),Width=420,Height=320},System.IO.Path.ChangeExtension(args[0],".rock-overview.png"));
        }
        var characterOverview=CheckCharacterOverview();
        if(args.Length>0) {Render(CheckCharacterOverview("PVE"),System.IO.Path.ChangeExtension(args[0],".pve.png"));Render(CheckCharacterOverview("PVP"),System.IO.Path.ChangeExtension(args[0],".pvp.png"));}
        if(args.Length>0)Render(characterOverview,Path.ChangeExtension(args[0],".character-overview.png"));
        var rockDir=Path.Combine(Path.GetTempPath(),"ecc-rock-ui-"+Guid.NewGuid());
        var rockService=new RockTrackingService(rockDir);rockService.Enable(true);
        var rockWindow=new RockTrackingWindow(rockService,"Example pilot","Zeolites");
        Check(rockWindow.FindName("Volume1")!=null&&rockWindow.FindName("Volume2")!=null,"Rock setup exposes independent per-laser volume controls");
        if(args.Length>0)Render(rockWindow,System.IO.Path.ChangeExtension(args[0],".rocks.png"));
        rockWindow.Close();Directory.Delete(rockDir,true);
        var noticesWindow=new NotificationCenterWindow();
        Check(noticesWindow.FindName("Rows")!=null,"Notification centre XAML loads");
        if(args.Length>0){((ItemsControl)noticesWindow.FindName("Rows")).ItemsSource=new[]{new CenterNotification{Source="PI",Title="Pilot A | 2 colonies",Detail="Planet I: UNDER 4 HOURS (estimated restart/refill)\nPlanet II: UNDER 4 HOURS (estimated restart/refill)",Active=true,Updated=DateTimeOffset.UtcNow}};Render(noticesWindow,System.IO.Path.ChangeExtension(args[0],".notifications.png"));}
        var waitingPlanner=new SkillPlannerWindow(new EvePilotDashboard {Summary=new(){CharacterId=-998,CharacterName="Waiting pilot"}},false);
        typeof(SkillPlannerWindow).GetMethod("Profile_Click",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)!.Invoke(waitingPlanner,new object[]{waitingPlanner,new RoutedEventArgs()});
        Check(((TextBlock)waitingPlanner.FindName("Summary")).Text.Contains("Waiting")&&((DataGrid)waitingPlanner.FindName("Steps")).Items.Count==0,"Planner opens before ESI data without inventing missing levels");
        waitingPlanner.ApplySnapshot(new EvePilotDashboard {Summary=new(){CharacterId=-997}});
        Check(((DataGrid)waitingPlanner.FindName("Steps")).Items.Count==0,"Waiting planner rejects another pilot's snapshot");
        waitingPlanner.ApplySnapshot(new EvePilotDashboard {Summary=new(){CharacterId=-998}});
        Check(((DataGrid)waitingPlanner.FindName("Steps")).Items.Count>30,"Waiting planner keeps chosen profile and populates automatically when skills arrive");
        var skillWindow = new SkillPlannerWindow(new EvePilotDashboard { Summary = new() { CharacterId = -999, CharacterName = "Planner test pilot" }, TrainingProfile = new() { Attributes = new[] { 164,165,166,167,168 }.Select((id,i) => new EveTrainingAttribute { DogmaAttributeId = id, Name = SkillPlanning.Attribute(id), Total=20+i }).ToList() } });
        Check(skillWindow.FindName("Steps") != null && ((DataGrid)skillWindow.FindName("ProfileGrid")).Items.Count >= 30, "Skill planner loads profile comparison and training plan controls");
        typeof(SkillPlannerWindow).GetMethod("Profile_Click", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(skillWindow,new object[] { skillWindow,new RoutedEventArgs() });
        Check(((DataGrid)skillWindow.FindName("Steps")).Items.Count > 30, "Profile action populates missing levels and prerequisites");
        if(args.Length>0) Render(skillWindow,System.IO.Path.ChangeExtension(args[0],".skills.png"));
        var omegaWindow = new OmegaWindow(); BackgroundOperations.Stop();
        Check(omegaWindow.FindName("Pilots") != null && omegaWindow.FindName("Expiry") != null,"Omega dashboard exposes tracked dates and clone information");
        ((DataGrid)omegaWindow.FindName("Pilots")).ItemsSource=new[]{new OmegaPilot {Id=42,Name="Example Pilot",Expiry=DateTimeOffset.UtcNow.AddDays(14),Account="Account A"}};
        ((DataGrid)omegaWindow.FindName("Pilots")).SelectedIndex=0;
        if(args.Length>0){Render(omegaWindow,System.IO.Path.ChangeExtension(args[0],".omega.png"));((TabControl)omegaWindow.FindName("OmegaTabs")).SelectedIndex=1;Render(omegaWindow,System.IO.Path.ChangeExtension(args[0],".omega-budget.png"));((TabControl)omegaWindow.FindName("OmegaTabs")).SelectedIndex=2;Render(omegaWindow,System.IO.Path.ChangeExtension(args[0],".omega-offers.png"));}
        var industryWindow = new IndustryWindow(); BackgroundOperations.Stop();
        Check(industryWindow.FindName("Recipes") != null && industryWindow.FindName("Materials") != null, "Industry dashboard XAML exposes blueprint and material planning");
        Check(((TabControl)industryWindow.FindName("ActivityTabs")).Items.Count==7,"Industry exposes all six activity tabs and an all-activities view");
        ((ListBox)industryWindow.FindName("Pilots")).ItemsSource = new[] { industryFixture };
        ((ListBox)industryWindow.FindName("Pilots")).SelectedIndex=0;
        if(args.Length>0)
        {
            ((TabControl)industryWindow.FindName("IndustryTabs")).SelectedItem=industryWindow.FindName("JobsTab");
            Render(industryWindow,System.IO.Path.ChangeExtension(args[0],".industry.png"));
            ((TabControl)industryWindow.FindName("IndustryTabs")).SelectedItem=industryWindow.FindName("BlueprintPlannerTab");
            Render(industryWindow,System.IO.Path.ChangeExtension(args[0],".planner.png"));
            ((TabControl)industryWindow.FindName("PlanTabs")).SelectedIndex=3;
            Render(industryWindow,System.IO.Path.ChangeExtension(args[0],".profitability.png"));
        }
        var operations = BackgroundOperations.Current;
        BackgroundOperations.Stop();
        // Window field initialization gets the same cancelled instance only via the constructor below;
        // use the normal singleton, then stop its deferred poll before processing layout.
        var window = new ContractsWindow();
        var current = BackgroundOperations.Current;
        current.Contracts.State.Rows = new() { good, Row(950, 2), wrong, unknown };
        foreach (var row in current.Contracts.State.Rows.Skip(1).Take(1)) ContractService.Evaluate(row, appraisal.RootElement, 90, 0.1m);
        current.Contracts.State.CorporationName = "Example Corporation";
        current.Contracts.State.CorporationId = 42;
        current.Contracts.State.History = new() { new ContractRow { CorporationId = 42, Issuer = "Example Miner", Acceptor = "Corporation Officer", JaniceUrl = "https://janice.e-351.com/a/example", Contract = new CorporationContract { Id = 123456, Status = "finished", AssigneeId = 42, Type = "item_exchange", AcceptorId = 123, Accepted = DateTimeOffset.UtcNow, Price = 650000000, Issued = DateTimeOffset.UtcNow.AddHours(-3) } } };
        current.Contracts.State.LastRefreshUtc = DateTimeOffset.UtcNow;
        typeof(ContractsWindow).GetMethod("Render", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly)!.Invoke(window, null);
        ((ComboBox)window.FindName("PilotCombo")).ItemsSource = new[] { new EvePilotProfile { CharacterName = "Corporation Data Toon" } };
        ((ComboBox)window.FindName("PilotCombo")).SelectedIndex = 0;
        BackgroundOperations.Stop();
        Check(((DataGrid)window.FindName("ContractsGrid")).Items.Count == 4, "Contract XAML loads and binds rows");
        ((DataGrid)window.FindName("ContractsGrid")).SelectedIndex = 1;
        Check(((DataGrid)window.FindName("HistoryGrid")).Items.Count == 1, "History view binds persisted acceptance records");
        if (args.Length > 0) { ((TabControl)window.FindName("ContractTabs")).SelectedIndex = 3; Render(window, args[0]); }
        var calendar = new System.Windows.Controls.Calendar { Style = (Style)window.FindResource("CommandCalendar"), DisplayDate = new DateTime(2026, 9, 11), SelectedDate = new DateTime(2026, 9, 11) };
        calendar.ApplyTemplate(); calendar.Measure(new Size(300, 330)); calendar.Arrange(new Rect(0, 0, 300, 330)); calendar.UpdateLayout();
        var calendarItem = (System.Windows.Controls.Primitives.CalendarItem)calendar.Template.FindName("PART_CalendarItem", calendar);
        var header = (Button)calendarItem.Template.FindName("PART_HeaderButton", calendarItem);
        header.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(calendar.DisplayMode == CalendarMode.Year, "Themed calendar header navigates to months");
        header.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(calendar.DisplayMode == CalendarMode.Decade, "Themed calendar header navigates to years");
        calendar.DisplayMode = CalendarMode.Month;
        var monthView = (Grid)calendarItem.Template.FindName("PART_MonthView", calendarItem);
        var day = monthView.Children.OfType<System.Windows.Controls.Primitives.CalendarDayButton>().First(b => b.DataContext is DateTime d && d == new DateTime(2026, 9, 15));
        day.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => {}, System.Windows.Threading.DispatcherPriority.ContextIdle);
        Check(calendar.SelectedDate == new DateTime(2026, 9, 15), "Themed calendar day selection remains functional");
        if (args.Length > 0) Render(new Window { Content = calendar, Width = 340, Height = 380 }, System.IO.Path.ChangeExtension(args[0], ".calendar.png"));
        var details = new ContractContentsWindow(current.Contracts, current.Sso, good, 0);
        Check(((TextBlock)details.FindName("ResultText")).Text == "CHECKS PASSED", "Contents XAML loads check summary");
        if (args.Length > 0)
        {
            ((DataGrid)details.FindName("ItemsGrid")).ItemsSource = new[] { new ContractItem { Name = "Compressed Veldspar", Quantity = 125000, Included = true, UnitVolume = 0.01 }, new ContractItem { Name = "Compressed Scordite", Quantity = 85000, Included = true, UnitVolume = 0.01 } };
            Render(details, System.IO.Path.ChangeExtension(args[0], ".contents.png"));
        }
        var setup = new ClientSetupWindow();
        BackgroundOperations.Stop();
        Check(setup.FindName("MoonPilot") is ComboBox && setup.FindName("ContractPilot") is ComboBox, "Setup exposes separate corporation readers");
        if (args.Length > 0) Render(setup, System.IO.Path.ChangeExtension(args[0], ".setup.png"));
        var moonWindow = new MoonReportWindow();
        BackgroundOperations.Stop();
        typeof(MoonReportWindow).GetMethod("ApplySnapshot", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(moonWindow, new object[] { moonSnapshot });
        Check(((DataGrid)moonWindow.FindName("OverviewFields")).Items.Count == 0, "Moon overview excludes unsupported historical active-field guesses");
        ((ComboBox)moonWindow.FindName("OverviewSystem")).SelectedItem = "TestOne";
        Check(((DataGrid)moonWindow.FindName("OverviewFields")).Items.Count == 0, "System selector keeps unsupported fields out of active view");
        ((ComboBox)moonWindow.FindName("OverviewSystem")).SelectedItem = "All systems";
        if (args.Length > 0) Render(moonWindow, System.IO.Path.ChangeExtension(args[0], ".moons.png"));
        if (args.Length > 0)
        {
            var fuelWindow = new MoonReportWindow(); BackgroundOperations.Stop();
            typeof(MoonReportWindow).GetMethod("ApplySnapshot", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(fuelWindow, new object[]{moonSnapshot});
            fuelWindow.FocusFuel();
            Render(fuelWindow, System.IO.Path.ChangeExtension(args[0], ".fuel.png"));
        }
        if (args.Length > 0)
        {
            var audit = new MoonReportWindow(); BackgroundOperations.Stop();
            var grid = (DataGrid)audit.FindName("AuditGrid");
            grid.ItemsSource = new[] { new MoonAuditView { MoonName="Joppaya VII - Moon 4", StructureName="Joppaya - Adventure", SystemName="Joppaya", Expired="11 Sept 2026 18:09", Fractured="09 Sept 2026 18:09", TotalMined="34.34M m3", TotalLeft="3.81M m3", Outcome="ORE LEFT", OutcomeBrush="#EF7770", Reliable=true, OreRows=new[] { new MoonOreRowView { Name="Zeolites", TypeId=45490, Color="#CE93D8", Mined="24.24M m3", Remaining="0 m3", InitialM3=24240000 }, new MoonOreRowView { Name="Sylvite", TypeId=45491, Color="#80CBC4", Mined="9.29M m3", Remaining="1.12M m3", InitialM3=10410000, RemainingM3=1120000 } } } };
            grid.RowDetailsVisibilityMode = DataGridRowDetailsVisibilityMode.Visible;
            ((TabControl)audit.FindName("MoonTabs")).SelectedIndex = 3;
            Render(audit, System.IO.Path.ChangeExtension(args[0], ".audit.png"));
        }
        if (args.Length > 0)
        {
            var piWindow = new PlanetaryWindow(); BackgroundOperations.Stop();
            var view = PlanetaryAnalysis.Build(piFixture, DateTimeOffset.UtcNow);
            ((ItemsControl)piWindow.FindName("Colonies")).ItemsSource = PlanetaryGroups.Build(view, new HashSet<string> { "pilot:1", "planet:1:40000001" });
            ((DataGrid)piWindow.FindName("Production")).ItemsSource = view.Production;
            ((ItemsControl)piWindow.FindName("FactorySummary")).ItemsSource = view.FactoryTiers;
            ((ItemsControl)piWindow.FindName("Refills")).ItemsSource = PlanetaryGroups.Build(view, new HashSet<string>(), true);
            Render(piWindow, System.IO.Path.ChangeExtension(args[0], ".pi.png"));
            var taxView=(PiEconomicsView)piWindow.FindName("PiEconomics");taxView.Refresh(piFixture);
            ((TabControl)piWindow.FindName("Tabs")).SelectedIndex=4;
            Render(piWindow,System.IO.Path.ChangeExtension(args[0],".pi-tax.png"));
            Check(((DataGrid)taxView.FindName("Planets")).Items.Count==piFixture.Colonies.Count,"PI tax table includes every pilot and planet without inventing POCO rates");
            ((TabControl)piWindow.FindName("Tabs")).SelectedIndex=0;
            var rememberedPi=new PiState();piWindow.CaptureOverviewLayout(rememberedPi);
            rememberedPi.OverviewColonyShare=0.45;rememberedPi.OverviewExtractionShare=0.4;
            var restoredPi=JsonSerializer.Deserialize<PiState>(JsonSerializer.Serialize(rememberedPi))!;
            piWindow.RestoreOverviewLayout(restoredPi);
            Check(((RowDefinition)piWindow.FindName("OverviewColoniesRow")).Height.Value==0.45&&((ColumnDefinition)piWindow.FindName("OverviewExtractionColumn")).Width.Value==0.4,"PI overview remembers both divider proportions through saved state");
            piWindow.RestoreOverviewLayout(new PiState{OverviewColonyShare=-1,OverviewExtractionShare=2});
            Check(Math.Abs(((RowDefinition)piWindow.FindName("OverviewColoniesRow")).Height.Value-2d/3)<0.001,"Invalid PI divider settings fall back to the usable default layout");

            ((DataGrid)piWindow.FindName("StockBudget")).ItemsSource = view.StockBudget.Concat(Enumerable.Range(0,6).Select(i=>new PiStockBudget{Name="Material "+i,Available=100000,Required=20000})).ToArray();
            var refillView=PlanetaryGroups.Build(view,new HashSet<string>(),true);foreach(var g in refillView)g.Expanded=true;
            ((ItemsControl)piWindow.FindName("Refills")).ItemsSource=refillView;
            ((TextBlock)piWindow.FindName("RefillSummary")).Text="Estimated contents | Collect finished output, then refill T1";
            ((TextBlock)piWindow.FindName("RefillStockStatus")).Text="Selected stockpile | Stock is allocated once across all refills";
            ((TabControl)piWindow.FindName("Tabs")).SelectedIndex=3;
            Render(piWindow,System.IO.Path.ChangeExtension(args[0],".refills.png"));
            Check(((DataGrid)piWindow.FindName("StockBudget")).ActualHeight>=32+((DataGrid)piWindow.FindName("StockBudget")).Items.Count*30+4,"PI stock budget grows beyond the former fixed cap to fit materials");
            var expandedBudget=(CheckBox)piWindow.FindName("ExpandBudget");expandedBudget.IsChecked=false;
            typeof(PlanetaryWindow).GetMethod("FitBudget",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)!.Invoke(piWindow,null);
            Check(((FrameworkElement)piWindow.FindName("BudgetContent")).Visibility==Visibility.Collapsed,"PI stock budget can collapse without hiding planet refills");
            expandedBudget.IsChecked=true;typeof(PlanetaryWindow).GetMethod("FitBudget",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)!.Invoke(piWindow,null);


            ((ItemsControl)piWindow.FindName("Extractors")).ItemsSource = PlanetaryExtractors.Build(view, new HashSet<string>(), DateTimeOffset.UtcNow);
            ((TabControl)piWindow.FindName("Tabs")).SelectedIndex = 1;
            ((CheckBox)piWindow.FindName("CompactExtractors")).IsChecked=false;
            typeof(PlanetaryWindow).GetMethod("ApplyExtractorMode",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)!.Invoke(piWindow,null);
            var extractorTestGroups = PlanetaryExtractors.Build(view, new HashSet<string>(), DateTimeOffset.UtcNow);
            foreach (var group in extractorTestGroups) group.Planets = Enumerable.Range(0, 15).SelectMany(_ => group.Planets.ToArray()).ToList();
            ((ItemsControl)piWindow.FindName("Extractors")).ItemsSource = extractorTestGroups;
            Render(piWindow, System.IO.Path.ChangeExtension(args[0], ".extractors.png"));
            var extractorScroll = (ScrollViewer)piWindow.FindName("ExtractorScroll");
            extractorScroll.RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, -120) { RoutedEvent = System.Windows.Input.Mouse.PreviewMouseWheelEvent });
            piWindow.UpdateLayout();
            Check(extractorScroll.VerticalOffset > 0, "Extractor page scrolls with the wheel over its nested tables");
            ((DataGrid)piWindow.FindName("CompactExtractorGrid")).ItemsSource = extractorTestGroups.SelectMany(g => g.Planets).SelectMany(p => p.Pins).ToList();
            ((CheckBox)piWindow.FindName("CompactExtractors")).IsChecked = true;
            typeof(PlanetaryWindow).GetMethod("ApplyExtractorMode", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(piWindow, null);
            Render(piWindow, System.IO.Path.ChangeExtension(args[0], ".extractors-compact.png"));
            Check(((DataGrid)piWindow.FindName("CompactExtractorGrid")).Visibility == Visibility.Visible && extractorScroll.Visibility == Visibility.Collapsed, "Extractor compact mode shows a single flat scrolling table");
        }
        var toast = new OperatingToast("Mazitah - Example Moon", "Glistening ore confirmed in the mining ledger. Open the moon overview to inspect the field.", () => {}, "GLISTENING MOON DETECTED");
        if (args.Length > 0) Render(toast, System.IO.Path.ChangeExtension(args[0], ".toast.png"));
        var appMarkup = System.Xml.Linq.XDocument.Load("App.xaml");
        var resources = appMarkup.Descendants().First(e => e.Name.LocalName == "ResourceDictionary");
        resources.SetAttributeValue(System.Xml.Linq.XNamespace.Xmlns + "x", "http://schemas.microsoft.com/winfx/2006/xaml");
        foreach (var source in resources.Descendants().SelectMany(e => e.Attributes("Source"))) source.Value = "/EVE Command Center;component/" + source.Value;
        System.Windows.Application.Current.Resources = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(resources.ToString());
        var previewSettings = new SettingsWindow(new SettingsService());
        Check(previewSettings.FindName("NavHotkeys") != null && previewSettings.FindName("NavThumbnails") == null && previewSettings.FindName("NavCrop") != null, "Settings retain shared hotkey/crop controls and remove obsolete thumbnail configuration");
        if (args.Length > 0) Render(previewSettings, System.IO.Path.ChangeExtension(args[0], ".preview.png"));
        Console.WriteLine($"{_checks} checks passed.");
    }
    private static void CheckBuybackPeriods()
    {
        var row = new ContractRow { CorporationId = 42, JaniceUrl = "https://janice.e-351.com/a/test", Contract = new CorporationContract { Id = 1, AssigneeId = 42, Status = "finished", Type = "item_exchange", Accepted = new DateTimeOffset(2024, 2, 29, 23, 59, 0, TimeSpan.Zero), Price = 100 } };
        var month = BuybackReport.Build(new[] { row }, 42, new DateTime(2024, 2, 10), "Month");
        Check(month.Count == 29 && month.Last().Value == 100, "Buyback month includes leap day and end-of-day acceptance");
        Check(BuybackReport.Build(new[] { row }, 42, new DateTime(2024, 3, 1), "Month").Sum(b => b.Count) == 0, "Adjacent month does not double-count acceptance");
        Check(BuybackReport.Start(new DateTime(2024, 3, 3), "Week") == new DateTime(2024, 2, 26), "Buyback weeks start Monday across month boundaries");
        Check(BuybackReport.Build(new[] { row }, 99, new DateTime(2024, 2, 1), "Year").Sum(b => b.Count) == 0, "Buyback chart isolates the selected corporation");
        row.Contract.Status = "cancelled";
        Check(BuybackReport.Build(new[] { row }, 42, new DateTime(2024, 2, 1), "Year").Sum(b => b.Count) == 0, "Cancelled contracts are excluded from completed buybacks");
        var ore = new MoonOreRowView { InitialM3 = 1000, RemainingM3 = 400, IskPerM3 = 10, MiningRate = 50 };
        Check(ore.RemainingPercent == 40 && ore.RemainingValue == 4000 && ore.IskPerHour == 1800000, "Ore bars, value and mining-rate estimate use consistent units");
    }

    private static void CheckMoonAlerts()
    {
        var seen = new Dictionary<string, DateTimeOffset>();
        var now = DateTimeOffset.UtcNow;
        var empty = new MoonReportSnapshot { LastRefreshUtc = now };
        Check(MoonMilestones.Observe(empty, 1, seen, now).Count == 0, "Moon alerts establish a quiet baseline");
        var snapshot = new MoonReportSnapshot { LastRefreshUtc = now, CalendarCards = new[] { new MoonCardView { PullId = "a", Status = "READY" }, new MoonCardView { PullId = "b", Status = "FIELD ACTIVE", IsJackpot = true } } };
        var alerts = MoonMilestones.Observe(snapshot, 1, seen, now);
        Check(alerts.Count == 3 && alerts.Any(a => a.Title.Contains("GLISTENING")), "Ready, fractured and Glistening fields create distinct alerts");
        seen = JsonSerializer.Deserialize<Dictionary<string, DateTimeOffset>>(JsonSerializer.Serialize(seen))!;
        Check(MoonMilestones.Observe(snapshot, 1, seen, now).Count == 0, "Moon milestone notifications do not repeat after restart");
        Check(MoonMilestones.Observe(snapshot, 2, seen, now).Count == 0, "Another corporation reader establishes its own baseline");
    }

    private static void CheckDiscordWebhooks()
    {
        Check(DiscordWebhookService.IsValidWebhookUrl("https://discord.com/api/webhooks/123456789/secret_TOKEN-abc"),
            "Discord webhook URL validation accepts an official HTTPS endpoint");
        Check(!DiscordWebhookService.IsValidWebhookUrl("http://discord.com/api/webhooks/123456789/token"),
            "Discord webhook rejects insecure HTTP");
        Check(!DiscordWebhookService.IsValidWebhookUrl("https://discord.com.evil.example/api/webhooks/123456789/token"),
            "Discord webhook rejects lookalike hosts");
        Check(!DiscordWebhookService.IsValidWebhookUrl("https://discord.com/api/webhooks/123456789/token?wait=true"),
            "Discord webhook rejects additional query data");
        string directory = Path.Combine(Path.GetTempPath(), "ecc-discord-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var service = new DiscordWebhookService(directory);
            service.SaveDestination("", "moon monitoring", "#moon-alerts",
                "https://discord.com/api/webhooks/123456789/secret_TOKEN-abc", true,
                new[] { DiscordWebhookService.MoonNotSet });
            var saved = service.Destinations().Single();
            Check(saved.AlertTypes.SequenceEqual(new[] { DiscordWebhookService.MoonNotSet }),
                "Discord filters are stored per destination");
            string onDisk = File.ReadAllText(Path.Combine(directory, "discord-webhooks.json"));
            Check(!onDisk.Contains("secret_TOKEN-abc"), "Discord webhook secret is encrypted at rest");
            Check(!saved.ProtectedUrl.Contains("secret_TOKEN-abc"), "Discord list never exposes webhook secrets");
            var reloaded = new DiscordWebhookService(directory);
            Check(reloaded.Destinations().Single().Channel == "#moon-alerts", "Discord destination survives restart");
            reloaded.ReconcileActive(DiscordWebhookService.MoonNotSet, Array.Empty<string>());
            reloaded.RemoveDestination(saved.Id);
            Check(reloaded.Destinations().Count == 0, "Discord destination can be removed");
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    private static void CheckDiscordPlanetaryAlertRules()
    {
        var now = DateTimeOffset.UtcNow;
        Check(DiscordWebhookService.AlertChoices.Any(x => x.Key == DiscordWebhookService.PiCollection), "Discord collection filter is configurable");
        Check(DiscordWebhookService.AlertChoices.Any(x => x.Key == DiscordWebhookService.PiFactoryRefill), "Discord factory refill filter is configurable");
        Check(DiscordWebhookService.AlertChoices.Any(x => x.Key == DiscordWebhookService.PiExtractorIdle), "Discord extractor inactivity filter is configurable");
        var state = new PiState();
        var analysis = new PiAnalysis();
        analysis.Hauls.Add(new PiHaulSummary { CharacterId = 42, Character = "Miner", Volume = 40499 });
        Check(PlanetaryDiscordAlerts.EvaluateAnalysis(analysis, state, now).Count == 0, "Discord collection remains quiet before 40,500 m3");
        using var document = JsonDocument.Parse("{\"pins\":[{\"pin_id\":1,\"extractor_details\":{\"cycle_time\":1800},\"expiry_time\":\"" + now.AddHours(-6).ToString("O") + "\"}]}");
        var colony = new PiColony { CharacterId = 42, Character = "Miner", PlanetId = 101, Planet = "Lava I", Fetched = now, LastUpdate = now.AddHours(-7), Layout = document.RootElement.Clone() };
        state.Colonies.Add(colony);
        analysis.Hauls[0].Volume = 40500;
        var events = PlanetaryDiscordAlerts.EvaluateAnalysis(analysis, state, now);
        Check(events.Count(e => e.Type == DiscordWebhookService.PiCollection) == 1, "Discord collection aggregates threshold per pilot");
        Check(events.Count(e => e.Type == DiscordWebhookService.PiExtractorIdle) == 1, "Discord detects extractor inactive beyond five hours");
        using var factoryJson = JsonDocument.Parse("{\"pins\":[{\"pin_id\":99}]}");
        var factory = new PiColony { CharacterId = 42, Character = "Miner", PlanetId = 102, Planet = "Factory II", Fetched = now, Layout = factoryJson.RootElement.Clone() };
        state.Colonies.Add(factory);
        analysis.Pins.Add(new PiRow { Colony = factory, Name = "Processor", Status = "COLLECT / REFILL (EST.)" });
        var grouped = PlanetaryDiscordAlerts.EvaluateAnalysis(analysis, state, now);
        Check(grouped.Count(e => e.Type == DiscordWebhookService.PiFactoryRefill) == 1, "Discord factory refill groups action by pilot");
        analysis.Hauls[0].Volume = 45000;
        Check(PlanetaryDiscordAlerts.EvaluateAnalysis(analysis, state, now).Any(e => e.Type == DiscordWebhookService.PiCollection && e.Key.EndsWith(":2")), "Discord collection escalates at 45,000 m3");
    }

    private static void CheckContractHistory()
    {
        var state = new ContractState();
        ContractRow History(long id, string status, DateTimeOffset? accepted = null) => new() { CorporationId = 42, Contract = new() { Id = id, Status = status, Accepted = accepted, AcceptorId = accepted.HasValue ? 123 : 0 } };
        var now = DateTimeOffset.UtcNow;
        Check(ContractService.RecordHistory(state, 42, new[] { History(1, "outstanding"), History(2, "finished", now.AddDays(-3)) }).Count == 0, "Historical acceptance import does not flood notifications");
        Check(ContractService.RecordHistory(state, 42, new[] { History(1, "finished", now) }).Count == 1, "Outstanding to accepted emits one acceptance");
        Check(state.History.Count == 2, "Contracts missing from later ESI pages remain archived");
        state = JsonSerializer.Deserialize<ContractState>(JsonSerializer.Serialize(state))!;
        Check(ContractService.RecordHistory(state, 42, new[] { History(1, "finished", now) }).Count == 0, "Accepted notification stays suppressed after restart");
        Check(ContractService.RecordHistory(state, 42, new[] { History(3, "cancelled") }).Count == 0, "Cancellation is not acceptance");
        state.LastRefreshUtc = now.AddMinutes(-1);
        Check(ContractService.RecordHistory(state, 42, new[] { History(4, "finished", now) }).Count == 1, "Contract created and accepted between polls is detected");
    }
    private static void CheckFitStacking()
    {
        double[] baseline = { 0.8, 0.4, 0.48, 0.64 };
        double[][] modules = { new[] { -43.125, -32.5, -32.5 }, new[] { -32.5, -32.5 }, new[] { -32.5, -32.5 }, new[] { -32.5, -32.5 } };
        double average = Enumerable.Range(0, 4).Average(i => EveFitDefenseStats.StackedResonance(baseline[i], modules[i]));
        var fit = new EveFitDefenseStats { Available = true, ShieldHp = 21000, ShieldAverageResonance = average, ShieldEhp = 21000 / average, ArmorEhp = 11000, StructureEhp = 12000, ShieldResonanceBeforeModules = baseline, ShieldModuleBonuses = modules };
        var boosted = fit.ApplyShieldCommandBoost(19.7, 19.7);
        double oldOverestimate = 21000 * 1.197 / (average * 0.803) + 23000;
        Check(boosted.OmniEhp < oldOverestimate - 10000, "Harmonizing burst shares hardener penalties instead of inflating EHP");
        Check(boosted.ArmorEhp == fit.ArmorEhp && boosted.StructureEhp == fit.StructureEhp, "Shield burst does not change low-slot armor or hull defenses");
        Check(EveFitDefenseStats.StackedResonance(1, new[] { -20.0 }) == 0.8, "A lone resistance bonus keeps its full strength");
        Check(Math.Abs(EveFitDefenseStats.StackedResonance(0.875, new[] { -32.5, -20.0 }) / EveFitDefenseStats.StackedResonance(1, new[] { -32.5, -20.0 }) - 0.875) < 0.00001, "Damage Control remains outside hardener and burst stacking");
    }

    private static MoonReportSnapshot CheckMoonRecovery()
    {
        var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ecc-moon-checks-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(directory);
        var now = DateTimeOffset.UtcNow;
        var state = new MoonReportState
        {
            MoonCsvImported = false,
            EsiKnownMoonIds = new() { 1, 2, 3, 4 },
            EsiKnownStructureIds = new() { 1, 2, 3, 4 }
        };
        for (int i = 1; i <= 4; i++)
        {
            string system = i <= 2 ? "TestOne" : "TestTwo";
            state.TypePrices[45490] = 1000; state.TypePrices[45491] = 500;
            state.Structures.Add(new EsiCorporationStructure { StructureId=i, TypeId=35835, Name=system+" - Refinery "+i, SystemId=i, FuelExpires=i==4?null:now.AddDays(i==1?12:i==2?65:110), Services=new(){new(){Name="Moon Drilling",State="online"}} });
            state.SystemNames[i]=system;
            state.FuelUpdatedUtc=now; state.FuelAssetsUpdatedUtc=now;
            state.FuelQuantityStatus="Fuel bay quantities shown from ESI snapshot. Alert threshold: 80 days.";
            state.TypeNames[4051]="Nitrogen Fuel Block";
            state.FuelAssets.Add(new EveAssetItem{LocationId=i,LocationFlag="StructureFuel",TypeId=4051,Quantity=1000*i});
            state.Profiles[i] = new MoonProfile { MoonId = i, StructureId = i, MoonName = system + " Moon " + i, StructureName = system + " - Refinery " + i, SystemName = system, ProfileConfigured = true, ZeolitesPercent = 50, SylvitePercent = 50, FieldLifetimeHours = 48 };
            state.Pulls["next" + i] = new MoonPullRecord { Id = "next" + i, MoonId = i, StructureId = i, MoonName = system + " Moon " + i, StructureName = system + " - Refinery " + i, SystemName = system, ExtractionStartUtc = now.AddHours(-12), ChunkArrivalUtc = now.AddDays(50), NaturalDecayUtc = now.AddDays(50).AddHours(3), SeenInLatestExtractionList = true };
        }
        // Two fields must be recovered without any ledger activity. One observed and one formerly misclassified natural fracture.
        state.Pulls["old3"] = new MoonPullRecord { Id = "old3", MoonId = 3, MoonName = "TestTwo Moon 3", StructureId = 3, ExtractionStartUtc = now.AddDays(-54), ChunkArrivalUtc = now.AddHours(-14), NaturalDecayUtc = now.AddHours(-11), FracturedUtc = now.AddHours(-12), EstimatedFieldExpiryUtc = now.AddHours(36) };
        state.Pulls["old4"] = new MoonPullRecord { Id = "old4", MoonId = 4, MoonName = "TestTwo Moon 4", StructureId = 4, ExtractionStartUtc = now.AddDays(-54), ChunkArrivalUtc = now.AddHours(-15), NaturalDecayUtc = now.AddHours(-12), OutcomeUnobserved = true, ExpiredUtc = now.AddHours(-10) };
        state.Pulls["anchor"] = new MoonPullRecord { Id="anchor",StructureId=99,MoonId=99,StructureName="Example Legacy Drill",SystemName="Example",FracturedUtc=now.AddDays(-5),ChunkArrivalUtc=now.AddDays(-5),ExpiredUtc=now.AddDays(-3),OutcomeUnobserved=true };
        var file = System.IO.Path.Combine(directory, "moon-report.json");
        System.IO.File.WriteAllText(file, JsonSerializer.Serialize(state));
        try
        {
            using var service = new MoonReportService(new EveSsoService(), directory);
            var snapshot = service.GetSnapshot();
            Check(snapshot.Fuel.Count==4 && snapshot.Fuel.Single(s=>s.StructureId==2).Quantity.Contains("2,000"), "Fuel snapshot joins bay quantities to the correct structure");
            Check(snapshot.CalendarCards.Where(c=>c.StructureId is >=1 and <=4).All(c=>c.StructureImageUri.Contains("35835")), "Moon icons use actual structure type IDs");
            var fields = snapshot.Cards.Where(c => c.MoonId is >= 1 and <= 4 && c.Status == "FIELD ACTIVE").ToArray();
            Check(fields.Length == 0, "Extraction schedules alone never invent currently active fields");
            Check(snapshot.InferredFieldCount >= 1, "Estimated historical fields remain separately labelled, not counted as observed");
            Check(snapshot.CalendarCards.Count(c => c.Status == "SCHEDULED" && c.MoonId <= 4) == 4, "Active fields do not erase upcoming extraction schedules");
            Check(service.GetSnapshot().CalendarCards.Count == snapshot.CalendarCards.Count, "Repeated snapshots do not duplicate recovered fields");
            var expired = (MoonReportSnapshot)typeof(MoonReportService).GetMethod("BuildSnapshot", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(service, new object[] { now.AddDays(3) })!;
            Check(expired.ActiveFieldCount == 0, "Recovered and observed fields expire without mining activity");
            Check(expired.Audit.Count >= 1, "Observed/estimated expired fields remain available for auditing");
            Check(expired.Audit.All(a=>a.ExpiredUtc.HasValue), "Despawn audit exposes typed timestamps for date sorting");
            var exported = service.ReportFields(now.UtcDateTime.Date.AddDays(-10), now.UtcDateTime.Date.AddDays(10));
            Check(exported.Count > 0 && exported.All(r=>r.FracturedUtc.HasValue || r.ExpiredUtc.HasValue),
                "Period detail includes observed pop/despawn events with typed dates");
            return snapshot;
        }
        finally { System.IO.File.Delete(file); System.IO.Directory.Delete(directory); }
    }
    private static async Task CheckAccessAsync()
    {
        var handler = new AccessEsi();
        using var http = new HttpClient(handler);
        var result = await CorporationAccessService.ProbeEndpointsAsync(http, "test", 123, true);
        Check(result.Allowed && handler.Paths.Any(p => p.Contains("structures")) && handler.Paths.Any(p => p.Contains("extractions")), "Moon gate checks both live structure and extraction endpoints");
        handler.Deny = "structures";
        try { await CorporationAccessService.ProbeEndpointsAsync(http, "test", 123, true); throw new Exception("Denied structures passed gate"); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Forbidden) { Check(true, "Scope approval cannot bypass denied structure permissions"); }
        handler.Deny = "contracts";
        try { await CorporationAccessService.ProbeEndpointsAsync(http, "test", 123, false); throw new Exception("Denied contracts passed gate"); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Forbidden) { Check(true, "Contract permissions are validated by ESI"); }
        handler.Deny = "";
        Check((await CorporationAccessService.ProbeEndpointsAsync(http, "test", 123, false)).Allowed, "Empty successful contract list still grants access");
        var folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ecc-access-" + Guid.NewGuid().ToString("N"));
        try
        {
            var pilots = new[] { new EvePilotProfile { CharacterId = 123, Scopes = new[] { MoonReportService.MiningScope, MoonReportService.StructureScope } } };
            var access = new CorporationAccessService(new(), http, folder, (_, _) => Task.FromResult("test"), () => Task.FromResult<IReadOnlyList<EvePilotProfile>>(pilots));
            access.State.MoonCharacterId = 123;
            await access.ValidateAsync(pilots);
            handler.Deny = "structures"; handler.DeniedStatus = (HttpStatusCode)429;
            await access.ValidateAsync(pilots);
            Check(access.CanReadMoons && access.MoonStatus.Contains("delayed"), "Rate limiting preserves recently verified Moon access");
            var restarted = new CorporationAccessService(new(), http, folder, (_, _) => Task.FromResult("test"), () => Task.FromResult<IReadOnlyList<EvePilotProfile>>(pilots));
            await restarted.ValidateAsync(pilots);
            Check(restarted.CanReadMoons, "Recent verification survives restart during an ESI outage");
            handler.DeniedStatus = HttpStatusCode.Forbidden;
            await access.ValidateAsync(pilots);
            Check(!access.CanReadMoons && access.State.VerifiedMoonId == 0, "Explicit permission denial revokes cached access");
            handler.DeniedStatus = HttpStatusCode.ServiceUnavailable;
            await access.ValidateAsync(pilots);
            Check(!access.CanReadMoons, "Transient errors cannot grant unverified or revoked access");
            handler.Deny = "";
            await access.ValidateAsync(pilots);
            Check(access.CanReadMoons, "Successful revalidation restores a hidden Moon tab");
            pilots[0].Scopes = pilots[0].Scopes.Append(ContractService.ReadScope).ToArray();
            access.State.ContractCharacterId = 123;
            await access.ValidateAsync(new[] { new EvePilotProfile { CharacterId = 123, Scopes = Array.Empty<string>() } });
            Check(access.CanReadContracts, "Stale setup scopes cannot hide freshly reauthorised Contracts");
            pilots[0].Scopes = Array.Empty<string>();
            await access.ValidateAsync(new[] { new EvePilotProfile { CharacterId = 123, Scopes = new[] { ContractService.ReadScope } } });
            Check(!access.CanReadContracts, "Stale UI grants cannot override currently missing permissions");
            access.State.MoonCharacterId = 456;
            await access.ValidateAsync(pilots);
            Check(!access.CanReadMoons, "Switching readers never inherits another character's access");
        }
        finally { if (System.IO.Directory.Exists(folder)) System.IO.Directory.Delete(folder, true); }

    }
    private sealed class AccessEsi : HttpMessageHandler
    {
        public string Deny = "";
        public HttpStatusCode DeniedStatus = HttpStatusCode.Forbidden;
        public List<string> Paths = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Paths.Add(path);
            var denied = Deny.Length > 0 && path.Contains(Deny);
            var body = path.Contains("characters/") ? "{\"name\":\"Test Pilot\",\"corporation_id\":42}" : path.EndsWith("corporations/42/") ? "{\"name\":\"Test Corporation\"}" : "[]";
            return Task.FromResult(new HttpResponseMessage(denied ? DeniedStatus : HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    private static void CheckMiningResidue()
    {
        var cardType = typeof(MiningFleetOverviewWindow).GetNestedType("FleetCard", System.Reflection.BindingFlags.NonPublic)!;
        var card = Activator.CreateInstance(cardType, nonPublic: true)!;
        var next = Activator.CreateInstance(cardType, nonPublic: true)!;
        var notified = new List<string>();
        ((System.ComponentModel.INotifyPropertyChanged)card).PropertyChanged += (_, e) => notified.Add(e.PropertyName ?? "");
        cardType.GetProperty("ResidueUnits")!.SetValue(next, 25L);
        cardType.GetProperty("MinedUnits")!.SetValue(next, 100.0);
        cardType.GetProperty("CritText")!.SetValue(next, "updated");
        cardType.GetMethod("UpdateFrom")!.Invoke(card, new[] { next });
        Check(notified.Contains("ResidueText") && notified.Contains("ResidueToolTip") &&
              (string)cardType.GetProperty("ResidueText")!.GetValue(card)! == MiningFleetOverviewWindow.FormatWaste(25, 100) &&
              (string)cardType.GetProperty("CritText")!.GetValue(card)! == "updated",
            "In-place card refresh updates computed waste bindings and subsequent stats");
        notified.Clear();
        cardType.GetProperty("MinedUnits")!.SetValue(next, 200.0);
        cardType.GetMethod("UpdateFrom")!.Invoke(card, new[] { next });
        Check(notified.Contains("ResidueText") && notified.Contains("ResidueToolTip"),
            "Collected ore alone refreshes waste percentage and exact-count tooltip");
        notified.Clear();
        cardType.GetProperty("ResidueUnits")!.SetValue(next, 0L);
        cardType.GetProperty("MinedUnits")!.SetValue(next, 0.0);
        cardType.GetMethod("UpdateFrom")!.Invoke(card, new[] { next });
        Check(notified.Contains("ResidueText") && (string)cardType.GetProperty("ResidueText")!.GetValue(card)! == "W: --",
            "Mining-day reset notifies waste display when totals return to zero");

        Check(MiningFleetOverviewWindow.FormatWaste(25, 100) == "W: " + 25.0.ToString("0.0") + "%",
            "Waste percentage uses collected ore as denominator, excluding residue");
        Check(MiningFleetOverviewWindow.FormatWaste(0, 100) == "W: " + 0.0.ToString("0.0") + "%" &&
              MiningFleetOverviewWindow.FormatWaste(10, 0) == "W: --",
            "Waste distinguishes zero residue from missing mined-ore denominator");
        Check(MiningFleetOverviewWindow.FormatWaste(150, 100) == "W: " + 150.0.ToString("0.0") + "%",
            "Waste-to-mined ratio can exceed 100 percent without being clamped");
        var now = DateTime.UtcNow;
        string prefix = $"[ {now:yyyy.MM.dd HH:mm:ss} ] (mining) ";
        string raw = prefix + "<color=0x77ffffff>Additional <font size=12><color=#ffff454b>1,234<color=0x77ffffff><font size=10> units depleted from asteroid as residue";
        Check(MiningResidueParser.TryParseAmount(raw, out var amount) && amount == 1234,
            "Residue parser reads units without counting timestamps or markup numbers");
        Check(!MiningResidueParser.TryParseAmount(prefix + "You mined 999 units of Veldspar", out _) &&
              !MiningResidueParser.TryParseAmount(prefix + "Additional nonsense units depleted as residue", out _) &&
              !MiningResidueParser.TryParseAmount(prefix + "Additional 999999999999999 units depleted as residue", out _),
            "Residue parser rejects collected yield, malformed amounts and overflow");
        using var monitor = new LogMonitorService();
        MiningEvent? live = null;
        monitor.MiningYield += e => live = e;
        typeof(LogMonitorService).GetMethod("ParseMiningLine", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(monitor, new object[] { raw, "Residue pilot" });
        Check(live?.MineType == "residue" && live.Amount == 1234 && live.OreType == "",
            "Live residue event remains separate from collected ore and carries no guessed ore name");

        string folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ecc-residue-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(folder);
        try
        {
            System.IO.File.WriteAllLines(System.IO.Path.Combine(folder, "sample.txt"), new[] { "Listener: Residue pilot", raw });
            using var history = new MiningHistoryService();
            var events = history.ScanCurrentDay(folder);
            Check(events.Count == 1 && events[0].MineType == "residue" && events[0].Amount == 1234,
                "Current-day raw log backfill recovers residue skipped by older versions");
            var store = new MiningDailyStore(folder);
            store.ReplaceCurrentDay(events);
            store.Record(now, "Residue pilot", "Veldspar", 500, false);
            store.Record(now, "Residue pilot", "", 66, false, isResidue: true);
            store.Record(now, "Other pilot", "", 15, false, isResidue: true);
            Check(store.GetResidueUnits("residue PILOT") == 1300 && store.GetResidueUnits("Other pilot") == 15,
                "Daily residue totals are isolated per pilot and include backfill plus live units");
            Check(store.GetCharacterUnitsByOre("Residue pilot")["Veldspar"] == 500 &&
                  store.GetAggregateRows().Count == 1 && store.GetActivitySummary("Residue pilot").Pulls == 1,
                "Residue does not inflate collected ore, profit input, cycle counts or mining activity");
            var restored = new MiningDailyStore(folder);
            Check(restored.GetResidueUnits("Residue pilot") == 1300,
                "Daily residue survives restart through the daily ledger");
            store.ReplaceCurrentDay(new[] { new MiningEvent { Timestamp = now.AddDays(-2), MineType = "residue", Amount = 999, CharacterName = "Residue pilot" } });
            Check(store.GetResidueUnits("Residue pilot") == 0,
                "Daily rebuild clears old residue and excludes events outside the mining day");
        }
        finally { System.IO.Directory.Delete(folder, true); }
    }

    private static void CheckMiningDailyActivityAccumulator()
    {
        string folder =
            System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "ecc-mining-daily-" +
                Guid.NewGuid().ToString("N"));

        System.IO.Directory.CreateDirectory(folder);

        try
        {
            DateTime start =
                MiningDailyStore
                    .GetCurrentDayStartUtc()
                    .AddMinutes(10);

            var store =
                new MiningDailyStore(folder);

            store.Record(start, "Miner One", "Veldspar", 100, false);
            store.Record(start.AddSeconds(60), "Miner One", "Veldspar", 100, false);
            store.Record(start.AddSeconds(120), "Miner One", "Veldspar", 100, false);
            store.Record(start.AddSeconds(400), "Miner One", "Veldspar", 100, false);

            MiningActivitySummary summary =
                store.GetActivitySummary("Miner One");

            Check(
                summary.Pulls == 4 &&
                summary.Breaks == 1 &&
                Math.Abs(summary.ActiveSeconds - 120) < 0.001 &&
                Math.Abs(summary.BreakSeconds - 280) < 0.001 &&
                Math.Abs(summary.ContinuityPercent - 30) < 0.001,
                "Mining-day activity accumulator preserves continuity and break math");

            var restored =
                new MiningDailyStore(folder);

            MiningActivitySummary afterRestart =
                restored.GetActivitySummary("Miner One");

            Check(
                afterRestart.Pulls == summary.Pulls &&
                afterRestart.Breaks == summary.Breaks &&
                Math.Abs(
                    afterRestart.ContinuityPercent -
                    summary.ContinuityPercent) < 0.001,
                "Mining-day activity accumulator rebuilds from JSONL without keeping a growing event list");

            Check(
                typeof(MiningDailyStore).GetField(
                    "_events",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.NonPublic) == null,
                "Mining-day live summaries do not retain the full day event list in memory");
        }
        finally
        {
            if (System.IO.Directory.Exists(folder))
                System.IO.Directory.Delete(folder, true);
        }
    }
    private static void CheckLogMonitorSessionPruning()
    {
        string folder =
            System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "ecc-log-prune-" +
                Guid.NewGuid().ToString("N"));

        System.IO.Directory.CreateDirectory(
            folder);

        try
        {
            string oldPath =
                System.IO.Path.Combine(
                    folder,
                    "old.txt");

            string unreadPath =
                System.IO.Path.Combine(
                    folder,
                    "unread.txt");

            string newPath =
                System.IO.Path.Combine(
                    folder,
                    "new.txt");

            string otherPath =
                System.IO.Path.Combine(
                    folder,
                    "other.txt");

            foreach (string path in
                     new[]
                     {
                         oldPath,
                         unreadPath,
                         newPath,
                         otherPath
                     })
            {
                System.IO.File.WriteAllText(
                    path,
                    "test");
            }

            DateTime now =
                DateTime.UtcNow;

            System.IO.File.SetLastWriteTimeUtc(
                oldPath,
                now.AddMinutes(-30));

            System.IO.File.SetLastWriteTimeUtc(
                unreadPath,
                now.AddMinutes(-20));

            System.IO.File.SetLastWriteTimeUtc(
                newPath,
                now.AddMinutes(-10));

            System.IO.File.SetLastWriteTimeUtc(
                otherPath,
                now.AddMinutes(-40));

            using var monitor =
                new LogMonitorService();

            Type monitorType =
                typeof(LogMonitorService);

            Type stateType =
                monitorType.GetNestedType(
                    "LogFileState",
                    System.Reflection.BindingFlags.NonPublic)!;

            Type logType =
                monitorType.GetNestedType(
                    "LogType",
                    System.Reflection.BindingFlags.NonPublic)!;

            object gameLog =
                Enum.Parse(
                    logType,
                    "GameLog");

            object tracked =
                monitorType.GetField(
                    "_trackedFiles",
                    System.Reflection.BindingFlags.NonPublic |
                    System.Reflection.BindingFlags.Instance)!
                    .GetValue(
                        monitor)!;

            var characterMap =
                (System.Collections.Concurrent.ConcurrentDictionary<string, string>)
                monitorType.GetField(
                    "_fileCharacterMap",
                    System.Reflection.BindingFlags.NonPublic |
                    System.Reflection.BindingFlags.Instance)!
                    .GetValue(
                        monitor)!;

            System.Reflection.MethodInfo tryAdd =
                tracked.GetType().GetMethod(
                    "TryAdd")!;

            System.Reflection.MethodInfo containsKey =
                tracked.GetType().GetMethod(
                    "ContainsKey")!;

            System.Reflection.PropertyInfo lastPosition =
                stateType.GetProperty(
                    "LastPosition")!;

            object AddState(
                string path,
                string character,
                bool fullyRead)
            {
                object state =
                    Activator.CreateInstance(
                        stateType,
                        true)!;

                stateType.GetProperty(
                    "Path")!
                    .SetValue(
                        state,
                        path);

                stateType.GetProperty(
                    "Type")!
                    .SetValue(
                        state,
                        gameLog);

                long length =
                    new System.IO.FileInfo(
                        path)
                        .Length;

                lastPosition.SetValue(
                    state,
                    fullyRead
                        ? length
                        : 0L);

                bool added =
                    (bool)tryAdd.Invoke(
                        tracked,
                        new object[]
                        {
                            path,
                            state
                        })!;

                if (!added)
                    throw new Exception(
                        "Failed to seed log-monitor regression state.");

                characterMap[path] =
                    character;

                return state;
            }

            bool Contains(
                string path) =>
                (bool)containsKey.Invoke(
                    tracked,
                    new object[]
                    {
                        path
                    })!;

            AddState(
                oldPath,
                "Miner One",
                true);

            object unreadState =
                AddState(
                    unreadPath,
                    "Miner One",
                    false);

            AddState(
                newPath,
                "Miner One",
                true);

            AddState(
                otherPath,
                "Miner Two",
                true);

            System.Reflection.MethodInfo prune =
                monitorType.GetMethod(
                    "PruneSupersededTrackedFiles",
                    System.Reflection.BindingFlags.NonPublic |
                    System.Reflection.BindingFlags.Instance)!;

            prune.Invoke(
                monitor,
                null);

            Check(
                !Contains(oldPath) &&
                Contains(unreadPath) &&
                Contains(newPath) &&
                Contains(otherPath) &&
                !characterMap.ContainsKey(
                    oldPath),
                "Log monitor retires fully consumed superseded sessions without dropping another pilot");

            lastPosition.SetValue(
                unreadState,
                new System.IO.FileInfo(
                    unreadPath)
                    .Length);

            prune.Invoke(
                monitor,
                null);

            Check(
                !Contains(unreadPath) &&
                Contains(newPath) &&
                Contains(otherPath) &&
                !characterMap.ContainsKey(
                    unreadPath),
                "Unread superseded logs stay tracked until their bytes are consumed");
        }
        finally
        {
            if (System.IO.Directory.Exists(
                    folder))
            {
                System.IO.Directory.Delete(
                    folder,
                    true);
            }
        }
    }

    private static async Task CheckRefreshAsync()
    {
        var folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "ecc-contract-checks-" + Guid.NewGuid().ToString("N"));
        var handler = new FakeEsi();
        using var service = new ContractService(new EveSsoService(), new HttpClient(handler), folder, (_, _) => Task.FromResult("test-only-token"));
        var pilot = new EvePilotProfile { CharacterId = 123, Scopes = ContractService.Scopes };
        int notifications = 0;
        service.NewContracts += rows => notifications += rows.Count;
        await service.RefreshAsync(pilot, CancellationToken.None, respectCooldown: false);
        Check(service.State.Rows.Count == 2 && handler.ContractPages == 2, "ESI pagination loads all outstanding contracts");
        Check(notifications == 0, "Refresh baseline does not flood notifications");
        Check(service.NextCheckUtc > DateTimeOffset.UtcNow.AddMinutes(4), "Contract scheduling honors ESI cache expiry");
        int beforeCooldown = handler.ContractPages;
        await service.RefreshAsync(pilot, CancellationToken.None);
        Check(handler.ContractPages == beforeCooldown, "Manual refresh cannot bypass provider cooldown");
        handler.AddNew = true;
        await service.RefreshAsync(pilot, CancellationToken.None, respectCooldown: false);
        Check(notifications == 1, "Refresh dispatches only the new contract");
        Check(handler.NameCalls == 1 && service.State.Rows.All(r => r.Issuer == "Example Miner"), "Issuer identities are batched once and cached across refreshes");
        var items = await service.ItemsAsync(service.State.Rows[0], pilot, CancellationToken.None);
        Check(items.Count == 2 && items.Any(i => !i.Included) && items[0].Name == "Test ore", "Contents preserve receive and provide directions");
        int calls = handler.ItemCalls;
        await service.ItemsAsync(service.State.Rows[0], pilot, CancellationToken.None);
        Check(handler.ItemCalls == calls, "Contents cache avoids repeat ESI reads");
        await service.OpenInGameAsync(1, pilot, CancellationToken.None);
        Check(handler.OpenedInGame, "In-game action uses ESI POST on selected character token");
        handler.Deny = true;
        try { await service.RefreshAsync(pilot, CancellationToken.None, respectCooldown: false); throw new Exception("Expected access error"); }
        catch (InvalidOperationException) { }
        Check(service.LastError != null && service.State.Rows.Count == 3 && !service.IsRefreshing, "Failed refresh preserves last successful snapshot");
        handler.Deny = false;
        handler.Throttle = true;
        try { await service.RefreshAsync(pilot, CancellationToken.None, respectCooldown: false); throw new Exception("Expected throttle"); }
        catch (Exception ex) when (ex.Message.Contains("rate limiting")) { }
        Check(service.NextCheckUtc > DateTimeOffset.UtcNow.AddMinutes(59), "Provider Retry-After extends the five-minute interval");
        using var restored = new ContractService(new EveSsoService(), new HttpClient(new FakeEsi()), folder);
        Check(restored.NextCheckUtc == service.NextCheckUtc && restored.State.EntityNames[999] == "Example Miner", "Cooldown and resolved names survive restart");
        Check(restored.State.Rows.Count == 3 && restored.State.SeenByCorporation[42].Count == 3, "Snapshot and deduplication state persist");
        // v3.6.73 journals contract transitions alongside the current snapshot.
        // Both files must persist through the reload assertions above.
        string statusHistoryPath = System.IO.Path.Combine(folder, "contract-status-history.jsonl");
        Check(System.IO.File.Exists(statusHistoryPath) &&
              System.IO.File.ReadLines(statusHistoryPath).Any(),
              "Contract refresh writes recoverable status observations");
        System.IO.Directory.Delete(folder, recursive: true);
    }
    private sealed class FakeEsi : HttpMessageHandler
    {
        public bool AddNew, Deny, OpenedInGame, Throttle;
        public int ContractPages, ItemCalls, NameCalls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = request.RequestUri!.AbsolutePath;
            if (path.Contains("/contracts/") && Deny) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            if (path.EndsWith("/contracts/") && Throttle)
            {
                var limited = new HttpResponseMessage((HttpStatusCode)429);
                limited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromHours(1));
                return Task.FromResult(limited);
            }
            string json;
            int pages = 1;
            if (path.Contains("/openwindow/contract/"))
            { OpenedInGame = request.Method == HttpMethod.Post && request.Headers.Authorization?.Parameter == "test-only-token"; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent)); }
            if (path == "/latest/universe/names/") { NameCalls++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[{\"id\":999,\"name\":\"Example Miner\"}]") }); }
            if (path.EndsWith("/items/")) { ItemCalls++; json = "[{\"type_id\":500,\"quantity\":10,\"is_included\":true},{\"type_id\":500,\"quantity\":2,\"is_included\":false}]"; }
            else if (path.EndsWith("/contracts/"))
            {
                ContractPages++; pages = 2;
                var ids = request.RequestUri.Query.Contains("page=1") ? new[] { 1L } : AddNew ? new[] { 2L, 3L } : new[] { 2L };
                json = JsonSerializer.Serialize(ids.Select(id => new { contract_id = id, issuer_id = 999, assignee_id = 42, start_location_id = 60008740, status = "outstanding", type = "item_exchange", price = 900, date_expired = DateTimeOffset.UtcNow.AddDays(3), title = "Test" }));
            }
            else if (path.Contains("/characters/")) json = "{\"corporation_id\":42,\"name\":\"Example Miner\"}";
            else if (path.Contains("/corporations/")) json = "{\"name\":\"Example Corporation\"}";
            else if (path.Contains("/stations/")) json = "{\"name\":\"Joppaya IX - Moon 9 - Ardishapur Family Bureau\"}";
            else if (path.Contains("/types/")) json = "{\"name\":\"Test ore\",\"volume\":0.1}";
            else throw new Exception("Unexpected request: " + path);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
            response.Headers.Add("X-Pages", pages.ToString());
            if (path.EndsWith("/contracts/")) response.Content.Headers.Expires = DateTimeOffset.UtcNow.AddMinutes(30);
            return Task.FromResult(response);
        }
    }
    private static void Render(Window window, string path)
    {
        var root = (FrameworkElement)window.Content;
        root.Resources.MergedDictionaries.Add(window.Resources);
        window.Content = null;
        TextElementForeground(root);
        int width = (int)window.Width - (window.WindowStyle==WindowStyle.None?0:40), height = (int)window.Height - (window.WindowStyle==WindowStyle.None?0:50);
        if(window.SizeToContent==SizeToContent.Height) {root.Measure(new Size(width,double.PositiveInfinity));height=Math.Max(height,(int)Math.Ceiling(root.DesiredSize.Height));}
        root.Measure(new Size(width, height)); root.Arrange(new Rect(0, 0, width, height)); root.UpdateLayout();
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => {}, System.Windows.Threading.DispatcherPriority.ContextIdle);
        root.UpdateLayout();
        var frame = new System.Windows.Threading.DispatcherFrame();
        var until = DateTime.UtcNow.AddSeconds(2);
        var timer = new System.Windows.Threading.DispatcherTimer { Interval=TimeSpan.FromMilliseconds(100) };
        timer.Tick += (_,_) => { if (DateTime.UtcNow >= until) { timer.Stop(); frame.Continue=false; } };
        timer.Start(); System.Windows.Threading.Dispatcher.PushFrame(frame);
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        var backdrop = new DrawingVisual();
        using (var context = backdrop.RenderOpen()) context.DrawRectangle(new SolidColorBrush(Color.FromRgb(7, 24, 27)), null, new Rect(0, 0, width, height));
        bitmap.Render(backdrop); bitmap.Render(root);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = System.IO.File.Create(path); encoder.Save(stream);
        window.Content = root;
    }
    private static void TextElementForeground(FrameworkElement element) => System.Windows.Documents.TextElement.SetForeground(element, new SolidColorBrush(Color.FromRgb(234, 247, 247)));
}
