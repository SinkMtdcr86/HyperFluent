using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Win32;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage.Pickers;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow : Window
{
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);

    private readonly ManagerRuntime manager;
    private readonly nint handle;
    private const string PreferencesPath = @"Software\HyperFluent";
    private const string Preferences = @"HKEY_CURRENT_USER\" + PreferencesPath;
    private bool loadPending;
    private Process? toolClient;
    private bool maintenanceRequested;
    private enum PageSection { Top, Tasks, Receiver, Modules, Settings, Handoff, Hotspot, Integration }
    private (NavigationViewItem Page, PageSection Section)? pendingSection;
    private int currentScope = -1;

    public MainWindow(bool uninstalling = false)
    {
        manager = new ManagerRuntime { AllowShare = AllowShare };
        pluginCatalog = new HardwarePluginCatalog();
        hardware = [new XiaomiModes(manager), new PanelBrightness(), .. pluginCatalog.Load()];
        InitializeComponent();
        Art.SettingsHeader(FeatureManagement, "modules");
        Art.SettingsHeader(MipcPlusSettings, "modules");
        Art.SettingsHeader(Feedback, "chat_more");
        Art.SettingsHeader(StartupSettings, "startup");
        Art.SettingsHeader(OsdSettings, "osd");
        App.SetWindowIcon(this);
        if (!uninstalling) ConfigureBackground();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(DragBar);
        SetupView.SizeChanged += (_, args) => SetupRail.Visibility = args.NewSize.Width >= 760 ? Visibility.Visible : Visibility.Collapsed;
        Nav.Loaded += (_, _) =>
        {
            Nav.ApplyTemplate();
            ((NavigationViewItem)Nav.SettingsItem).Icon = Art.Icon("settings", 20);
        };
        Nav.DisplayModeChanged += (_, args) => PageTitle.Margin =
            new Thickness(args.DisplayMode == NavigationViewDisplayMode.Minimal ? 32 : 0, 0, 0, 18);
        handle = Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        double scale = GetDpiForWindow(handle) / 96.0;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        int width = Math.Min((int)(1110 * scale), area.Width - 40);
        int height = Math.Min((int)(780 * scale), area.Height - 40);
        AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - width) / 2,
            area.Y + (area.Height - height) / 2, width, height));
        ((OverlappedPresenter)AppWindow.Presenter).PreferredMinimumWidth = (int)(550 * scale);
        PcName.Text = Environment.MachineName;
        const string bios = @"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\BIOS";
        Computer.Text = $"{Registry.GetValue(bios, "SystemManufacturer", null)}  {Registry.GetValue(bios, "SystemProductName", null)}   ·   Windows {Environment.OSVersion.Version.Build}";
        if (uninstalling) Nav.Visibility = Visibility.Collapsed;
        else Nav.SelectedItem = HomeNav;
    }

    internal async Task Start(string[] arguments)
    {
        bool startup = arguments is ["--background"];
        bool quick = arguments is ["--send", ..] or ["--control-center"];
        string? mode = ConfiguredMode;
        var draft = Registry.GetValue(Preferences, "SetupDraft", null) as string;
        var pinned = Registry.GetValue(Preferences, "RuntimeVersion", null) as string;
        if (pinned != null && ManagerRuntime.Versions.Contains(pinned)) manager.SelectVersion(pinned);
        else if (ManagerRuntime.Versions.FirstOrDefault(ManagerRuntime.Installed) is { } installed)
            manager.SelectVersion(installed);
        bool configure = draft != null || mode == null && !(ConsentGiven && RuntimePresent);
        if (mode != LocalMode && pinned != null && (!ManagerRuntime.Versions.Contains(pinned) || !RuntimePresent)) configure = true;
        if (startup && (configure || mode == LocalMode))
        {
            Close();
            return;
        }
        manager.UseOfficialHost = mode == CoexistMode;
        if (configure) ShowSetup(arguments);
        if (configure || mode == LocalMode || !startup && !quick) Activate();
        await Execute(async () =>
        {
            if (Registry.GetValue(Preferences, "Theme", null) is int theme)
                Root.RequestedTheme = (ElementTheme)theme;
            ThemeChoice.SelectedIndex = (int)Root.RequestedTheme;
            loginSession = startup;
            background = Registry.GetValue(Preferences, "KeepRunning", null) is 1;
            AddTools();
            if (configure)
            {
                await BeginSetup(draft);
                return;
            }
            if (mode == LocalMode)
            {
                SetLocalView(true);
                Nav.SelectedItem = HardwareNav;
                return;
            }
            if (quick) return;
            await manager.ConnectAsync();
            try { await RegisterDefaultExtension(startup); }
            catch (Exception error) when (IsOperationError(error))
            {
                if (startup) ShowToast(null, "warning", "互传右键菜单未更新", "点击查看 Windows 集成设置。", 6, () =>
                {
                    Reopen([], false);
                    OpenSection((NavigationViewItem)Nav.SettingsItem, PageSection.Integration);
                });
                else Show($"互传右键菜单未更新 · {error.Message}", InfoBarSeverity.Warning);
            }
            if (!startup)
            {
                if (pinned == null) Registry.SetValue(Preferences, "RuntimeVersion", ManagerRuntime.Version);
                if (mode == null) Registry.SetValue(Preferences, "SetupMode", manager.ManagedRuntime ? StandaloneMode : TakeoverMode);
                await StartLoginShare();
                _ = LoadRunningProfile();
            }
            else if (manager.AwaitingAutomaticServices())
            {
                loginDeadline = Environment.TickCount64 + 180_000;
                loginWait.Start();
            }
            else await StartLoginShare();
        });
        if (quick && !configure)
        {
            if (Notice.IsOpen) Activate();
            else Reopen(arguments);
        }
        if (startup && !loginWait.IsEnabled) FinishLogin();
    }

    private void OpenTool(NavigationViewItem page, PageSection section = PageSection.Top)
    {
        if (Nav.DisplayMode != NavigationViewDisplayMode.Expanded) Nav.IsPaneOpen = false;
        FeaturesNav.IsExpanded = Nav.IsPaneOpen;
        OpenSection(page, section);
    }

    private void OpenSection(NavigationViewItem page, PageSection section)
    {
        pendingSection = (page, section);
        if (!page.Equals(Nav.SelectedItem)) Nav.SelectedItem = page;
        else if (Busy.IsActive) loadPending = true;
        else LoadSelectedPage();
    }

    private void Navigate(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        var page = args.SelectedItem as NavigationViewItem;
        if (page == null || Body == null)
            return;
        if (pendingSection?.Page != page) pendingSection = null;
        var selected = (page.Tag as string) switch
        {
            "home" => Home, "computer" => ComputerPage, "share" => Share, "devices" => Devices, "tools" => ToolPage, "runtime" => Runtime,
            "hardware" => HardwareRows,
            "connection" or "smartDesktop" or "padMirrorClone" or "padMirrorExtend" or "padShare" or "clipboardSync" or "cameraCooperation" => Features,
            _ => Settings
        };
        Heading.Text = args.IsSettingsSelected ? "设置" : page.Content.ToString();
        if (selected == Settings)
        {
            ActiveMode.Text = ConfiguredMode is { } mode ? $"当前：{mode}" : "尚未完成配置";
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(ConfigureButton, ActiveMode.Text);
        }
        if (selected != Settings) FeatureManagement.IsExpanded = StartupSettings.IsExpanded = OsdSettings.IsExpanded = false;
        if (selected != ComputerPage) ComputerDetails.IsExpanded = ComputerShortcuts.IsExpanded = false;
        foreach (var child in Body.Children)
            child.Visibility = child == selected ? Visibility.Visible : Visibility.Collapsed;
        Scroll.ChangeView(null, 0, null, true);
        loadPending = selected != Runtime && (selected != Home || manager.Listening);
        if (loadPending && !Busy.IsActive) LoadSelectedPage();
    }

    private async void LoadSelectedPage()
    {
        loadPending = false;
        await Execute(LoadPage);
    }

    private async Task LoadPage()
    {
        var section = pendingSection?.Section ?? PageSection.Top;
        pendingSection = null;
        if (Home.Visibility == Visibility.Visible && manager.Listening)
        {
            await LoadDevices();
            await LoadTasks();
            await ReadFeatures(overview: true);
            _ = LoadRunningProfile();
        }
        else if (ComputerPage.Visibility == Visibility.Visible) await LoadComputer();
        else if (Share.Visibility == Visibility.Visible)
        {
            await LoadTargets();
            await LoadTasks();
            if (Receiver.IsEnabled) await LoadReceiver();
        }
        else if (Devices.Visibility == Visibility.Visible) await LoadDevices();
        else if (ToolPage.Visibility == Visibility.Visible)
        {
            foreach (var tool in optionalTools) await tool.RefreshAsync();
        }
        else if (HardwareRows.Visibility == Visibility.Visible) await LoadHardware();
        else if (!localView && Settings.Visibility == Visibility.Visible)
        {
            if (OsdSettings.IsExpanded) LoadOsdSettings();
            RefreshSendTo();
            RefreshExtension();
            if (StartupSettings.IsExpanded) await LoadStartup();
            if (manager.Ready && manager.ProcessStatus(@"MiSmartShare\MiSmartShareHost") == "运行中")
                await ReadAccountDevices();
            _ = LoadProfileForDisplay();
            if (FeatureManagement.IsExpanded && Settings.Visibility == Visibility.Visible)
                await ReadFeatures();
            if (MipcPlusSettings.IsExpanded && Settings.Visibility == Visibility.Visible)
                LoadMipcPlusSettings();
        }
        else if (Features.Visibility == Visibility.Visible)
            await LoadInterconnectSettings((string)((NavigationViewItem)Nav.SelectedItem).Tag, section: section);

        switch (section)
        {
            case PageSection.Tasks: RevealSection(requests.Count > 0 ? Requests : TaskHeading); break;
            case PageSection.Receiver: RevealSection(Receiver.IsEnabled ? Receiver : ShareModule); break;
            case PageSection.Modules: RevealSection(FeatureManagement); break;
            case PageSection.Integration: RevealSection(IntegrationHeading); break;
            case PageSection.Settings: RevealSection(SettingRows); break;
        }
    }

    private void RevealSection(FrameworkElement target)
    {
        if (loadPending) return;
        Scroll.UpdateLayout();
        target.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0 });
    }

    private void Show(string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        if (Configuring)
        {
            SetupNotice.Message = message;
            SetupNotice.Severity = severity;
            SetupNotice.IsOpen = true;
            return;
        }
        if (quickWindow != null)
        {
            quickNotice.Message = message;
            quickNotice.Severity = severity;
            quickNotice.IsOpen = true;
            return;
        }
        Notice.Message = message;
        Notice.Severity = severity;
        Notice.IsOpen = true;
    }

    private static bool IsOperationError(Exception error) => error is IOException or InvalidOperationException or Win32Exception or Thrift.TException
        or UnauthorizedAccessException or TimeoutException or JsonException or KeyNotFoundException or COMException
        or FormatException or InvalidDataException or System.Xml.XmlException or OverflowException or System.Management.ManagementException or OperationCanceledException;

    private async Task Execute(Func<Task> operation, bool passive = false)
    {
        if (Busy.IsActive)
        {
            Show("上一项操作尚未完成，请稍后操作。", InfoBarSeverity.Warning);
            return;
        }
        Busy.IsActive = true;
        if (Configuring)
        {
            SetupProgress.IsIndeterminate = true;
            SetupStatus.Text = $"正在核对{SetupHeading.Text}…";
            manager.ReportStep = ShowSetupStep;
            SetupBusy.Visibility = Visibility.Visible;
            SetupScroll.IsEnabled = SetupBack.IsEnabled = SetupNext.IsEnabled = false;
            if (!passive) SetupNotice.IsOpen = false;
        }
        bool wasListening = manager.Listening;
        Body.IsHitTestVisible = quickBody.IsHitTestVisible = false;
        if (!passive) Notice.IsOpen = quickNotice.IsOpen = false;
        try
        {
            await operation();
            if (!Configuring && !wasListening && manager.Listening && AppWindow.IsVisible && Home.Visibility == Visibility.Visible && !loadPending)
            {
                await LoadTasks();
                await ReadFeatures(overview: true);
            }
        }
        catch (OperationCanceledException)
        {
            Show("互联响应超时。请先查询当前状态，避免重复操作。", InfoBarSeverity.Warning);
        }
        catch (Exception error) when (IsOperationError(error))
        {
            Show(error.Message, InfoBarSeverity.Error);
        }
        finally
        {
            if (SetupBusy.Visibility == Visibility.Visible)
            {
                SetupBusy.Visibility = Visibility.Collapsed;
                manager.ReportStep = null;
                SetupScroll.IsEnabled = SetupBack.IsEnabled = SetupNext.IsEnabled = true;
            }
            Body.IsHitTestVisible = quickBody.IsHitTestVisible = true;
            if (!passive) UpdateDashboard();
            Busy.IsActive = false;
            if (maintenanceRequested)
            {
                maintenanceRequested = false;
                DispatcherQueue.TryEnqueue(ExitForMaintenance);
            }
            if (dismissInactiveQuick) DispatcherQueue.TryEnqueue(DismissInactiveQuick);
            if (toolClient is { HasExited: true }) ResumeAfterTools();
            else if (pendingFiles is { } selection)
            {
                pendingFiles = null;
                ShowQuickWindow(selection);
            }
            else if (loadPending) LoadSelectedPage();
        }
    }

    private void UpdateDashboard()
    {
        UpdateOsd();
        UpdateFnKWatcher();
        tray.Visible = !Configuring;
        clipboardTray.Visible = !Configuring && ShowClipboardTray;
        PromoteTrayIcons();
        InstallInfo.Text = manager.Ready
            ? $"{(manager.ManagedRuntime ? "独立部署" : "复用原版")}  ·  {ManagerRuntime.Version}  ·  已验证小米签名\n{manager.DirectoryPath}"
            : $"支持小米电脑管家 {ManagerRuntime.Version}，可从小米官网下载或选择本地 EXE、ZIP。";
        RemoveRuntime.Visibility = manager.ManagedRuntime ? Visibility.Visible : Visibility.Collapsed;
        DirectPanel.Visibility = RemoveRuntime.Visibility;
        PadDriversPanel.Visibility = CastDriversPanel.Visibility = CameraDriversPanel.Visibility = RemoveRuntime.Visibility;
        Versions.Text = $"HyperFluent  {typeof(App).Assembly.GetName().Version!.ToString(3)}\n小米电脑管家  {(manager.Ready ? ManagerRuntime.Version : "未连接")}\n适配层  {(manager.Ready ? manager.Adapter : "未加载")}";
        ProcessRows.Children.Clear();
        ServiceRows.Children.Clear();
        ServiceStartup.Children.Clear();
        var processes = new[] { ("主客户端", "XiaomiPCManager"), ("业务宿主", "XiaomiHost"),
            ("互联宿主", @"MiSmartShare\MiSmartShareHost"), ("剪贴板", "XiaomiClipboard") };
        var states = processes.ToDictionary(item => item.Item2, item => manager.Ready ? manager.ProcessStatus(item.Item2) : "未连接");
        bool client = states["XiaomiPCManager"] == "运行中";
        bool share = states[@"MiSmartShare\MiSmartShareHost"] == "运行中";
        bool needsServices = manager.ManagedRuntime && ManagerRuntime.Interconnect.Any(name => manager.Services[name] != "running");
        bool setup = !manager.Ready || needsServices;
        SetupAction.Visibility = setup ? Visibility.Visible : Visibility.Collapsed;
        SetupAction.Content = manager.Ready ? "启用互联服务" : "导入小米电脑管家";
        HomeActions.Visibility = setup ? Visibility.Collapsed : Visibility.Visible;
        HomeDrop.AllowDrop = !setup;
        DropHint.Visibility = HomeActions.Visibility;
        if (!lastDevices.HasValue)
            HomeDevices.Text = setup ? "启用互联服务后可查看设备。" :
                manager.Listening ? "正在获取设备列表…" : "选择「全部设备」查找设备。";
        AccountCheck.Visibility = !localView && manager.ManagedRuntime ? Visibility.Visible : Visibility.Collapsed;
        if (manager.ManagedRuntime) AccountCheck.Content ??= LoginCheckRow();
        EnableServices.Visibility = needsServices ? Visibility.Visible : Visibility.Collapsed;
        StopServices.Visibility = ManagedInterconnect("running").Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        RemoveServices.Visibility = ManagedInterconnect("running", "stopped").Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        RemoveServices.IsEnabled = manager.LanServices.Count == 0;
        Summary.Text = !manager.Ready ? "先导入小米电脑管家运行时，再与附近设备互传文件。" :
            loginWait.IsEnabled ? "正在等待 Windows 启动互联服务，最长 3 分钟。" :
            needsServices ? $"互联服务已运行 {ManagedInterconnect("running").Length} / {ManagerRuntime.Interconnect.Length} 项。启用其余服务需要管理员权限。" :
            manager.Listening ? "独立互联已启动，正在监听设备和传输请求。" :
            toolClient != null ? "原版管家正在管理互联。请从小米电脑管家托盘退出以恢复独立互联。" :
            share ? "互联进程正在运行。选择文件后点击设备发送。" :
            client ? "互联进程尚未启动。请打开管家，检查首次使用提示。" :
            "查找附近设备或查看接收设置时将启动小米互联。";
        if (!share) signedIn = null;
        if (!manager.Ready || AccountServiceUnavailable) SetProfile(null);
        if (!localView && Settings.Visibility == Visibility.Visible) AccountCard.Content = AccountPanel();
        StartButton.Content = manager.OwnsHost ? "停止互联" : "启动互联";
        StartButton.IsEnabled = !client && (manager.OwnsHost || (!setup && !share));
        foreach (var (name, executable) in processes)
            ProcessRows.Children.Add(Row(name, executable + ".exe", new TextBlock { Text = states[executable] }));
        foreach (var (service, state) in manager.Services)
        {
            var title = service switch
            {
                "XiaomiService" => "管家服务", "micont_service" => "互联服务", "MAFSvr" => "设备框架",
                "DistributedService" => "设备协同", "dist_service" => "分布式文件", "handoff_service" => "应用接力",
                "MiService" => "小米账号服务",
                "MiDeviceService" => "小米设备服务",
                "MiPlayCastService" => "无线投屏", _ => service
            };
            string status = state switch
            {
                "missing" => "未注册", "external" => "其他安装", "running" => "运行中", "stopped" => "已停止",
                "starting" => "启动中", "stopping" => "停止中", _ => "已暂停"
            };
            var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            void AddAction(string label, string action)
            {
                var button = new Button { Content = label };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, $"{label}{title}");
                button.Click += async (_, _) => await ChangeServices(label, action, [service]);
                controls.Children.Add(button);
            }
            if (service == "MiService" && manager.ManagedRuntime && state is "stopped" or "missing")
            {
                var enable = new Button { Content = "启用" };
                enable.Click += async (_, _) => await Execute(async () => { await EnsureAccount(); });
                controls.Children.Add(enable);
            }
            else if (manager.ManagedRuntime && state is "stopped" or "missing")
                AddAction(state == "missing" ? "启用" : "启动", "start");
            if (state is "running" && service is not ("MiService" or "MiDeviceService"))
                AddAction("停止", "stop");
            if (state is "running" or "stopped" && !manager.LanServices.Contains(service)
                && (service != "MiService" || manager.LanServices.Count == 0))
                AddAction("移除", "remove");
            if (manager.StartupModes.TryGetValue(service, out int mode))
                status += mode switch { 2 => "  ·  自动", 3 => "  ·  手动", 4 => "  ·  禁用", _ => $"  ·  {mode}" };
            if (service is "MiService" or "MiDeviceService" && manager.StartupModes.ContainsKey(service))
                status += "  ·  原厂保护，移除后可能需要重启";
            ServiceRows.Children.Add(Row(title, $"{service}  ·  {status}", controls));
        }
        if (manager.ManagedRuntime && (manager.StartupModes.ContainsKey("micont_service") || manager.LanServices.Count != 0))
        {
            ServiceStartup.Children.Add(LanRepairRow());
            ServiceStartup.Children.Add(LoginCheckRow());
        }
        if (manager.ManagedRuntime) AddServiceStartup(ServiceStartup);
    }

    private async Task ChangeServices(string label, string action, string[] services) => await Execute(async () =>
    {
        if (action != "start" && manager.OwnsHost)
            throw new InvalidOperationException("请先停止独立互联，再更改服务。");
        bool accountRemoval = action == "remove" && services is ["MiService"];
        string description = accountRemoval ? "将删除账号服务注册。原厂保护的进程会继续运行至退出，可能需重启电脑才能完成移除。登录功能将不可用。" :
            action == "start" ? "缺少的服务会通过小米签名程序注册，按需手动启动。" :
            "正在使用这些服务的连接和传输可能中断。移除服务后仍然保留程序文件。";
        if (await Confirm($"{label}系统服务", $"{description}\n\n{string.Join("\n", services)}", label))
        {
            await manager.ManageAsync(action, services);
            Show(accountRemoval && manager.Services["MiService"] != "missing"
                ? "已提交移除，请重启电脑后检查账号服务状态。" : $"已{label}，服务状态已核对。", InfoBarSeverity.Success);
        }
    });

    private async void StartServices(object sender, RoutedEventArgs args) =>
        await ChangeServices("启用", "start", ManagerRuntime.Interconnect);

    private string[] ManagedInterconnect(params string[] states) =>
        ManagerRuntime.Interconnect.Where(name => manager.Services.TryGetValue(name, out var state) && states.Contains(state)).ToArray();

    private async void StopInterconnect(object sender, RoutedEventArgs args) =>
        await ChangeServices("停止", "stop", ManagedInterconnect("running"));

    private async void RemoveInterconnect(object sender, RoutedEventArgs args) =>
        await ChangeServices("移除", "remove", ManagedInterconnect("running", "stopped"));

    private Grid Row(string title, string detail, FrameworkElement action) => Row(title, detail, action, out _);

    private Grid Row(string title, string detail, FrameworkElement action, out TextBlock description, string? icon = null, double iconSize = 40)
    {
        var row = new Grid { Style = (Style)Root.Resources["Panel"], Tag = title + " " + detail };
        if (icon != null)
        {
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(Art.Icon(icon, iconSize));
            row.ColumnSpacing = 10;
        }
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var label = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        label.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap });
        description = new TextBlock { Text = detail, Style = (Style)Root.Resources["Detail"] };
        label.Children.Add(description);
        Grid.SetColumn(label, row.ColumnDefinitions.Count - 2);
        row.Children.Add(label);
        Grid.SetColumn(action, row.ColumnDefinitions.Count - 1);
        action.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(action);
        return row;
    }

    private Grid SwitchRow(string title, string detail, bool initial, Func<bool, Task<bool>> apply, string? icon = null)
    {
        var toggle = new ToggleSwitch { IsOn = initial, OnContent = "开", OffContent = "关", MinWidth = 0 };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(toggle, title);
        bool current = initial;
        toggle.Toggled += async (_, _) =>
        {
            if (toggle.IsOn == current)
                return;
            bool requested = toggle.IsOn;
            await Execute(async () =>
            {
                current = await apply(requested);
                if (requested != current)
                    Show("读回状态与请求不同，请检查客户端。", InfoBarSeverity.Warning);
            });
            toggle.IsOn = current;
        };
        return Row(title, detail, toggle, out _, icon, 26);
    }

    private void ViewAccount(object sender, RoutedEventArgs args)
    {
        Nav.SelectedItem = Nav.SettingsItem;
        Scroll.ChangeView(null, 0, null, true);
    }

    private async void ManageDirect(object sender, RoutedEventArgs args) => await Execute(async () =>
    {
        bool? requested = DirectAction.Tag as bool?;
        if (requested.HasValue)
        {
            string explanation = requested.Value
                ? "仅在当前 Wi-Fi Direct 虚拟网卡上允许本地子网访问以下托管程序。\n\nmicont_service.exe · UDP\nMiSmartShareHost.exe · TCP 和 UDP 端口 49152–65535\n\n三条入站规则持续生效，可随时移除。"
                : "移除 HyperFluent 创建的入站规则。正在进行的直连传输可能中断。";
            if (!await Confirm("Wi-Fi Direct 互传", explanation, (string)DirectAction.Content)) return;
            await ManagerRuntime.SetDirectAsync(requested.Value);
        }
        string state = await ManagerRuntime.DirectStatusAsync();
        DirectHint.Text = state switch
        {
            "enabled" => "已允许互联服务和宿主在 Wi-Fi Direct 网卡上接收本地子网的互传连接。",
            "missing" => "没有 HyperFluent 入站规则。若传输失败，可允许互联服务使用直连网络。",
            "changed" => "规则或网卡已变化。可移除原规则并重新允许直连。",
            _ => throw new InvalidDataException("无法识别网络规则状态。")
        };
        DirectAction.Tag = state == "missing";
        DirectAction.Content = state == "missing" ? "允许直连" : "移除规则";
        if (requested.HasValue && state != (requested.Value ? "enabled" : "missing"))
            throw new InvalidOperationException("直连规则未达到预期状态。");
    });
    private async void ManagePadDrivers(object sender, RoutedEventArgs args) => await Execute(() =>
        UpdatePadDrivers((Button)sender, ((Button)sender).Tag as bool?));

    private async Task UpdatePadDrivers(Button action, bool? install)
    {
        bool cast = action == CastDriversAction;
        bool camera = action == CameraDriversAction;
        var (group, title, hint) = camera ? ("camera-drivers", "摄像头协同驱动", CameraDriversHint) :
            cast ? ("cast-drivers", "平板投屏驱动", CastDriversHint) : ("pad-drivers", "平板键鼠共享驱动", PadDriversHint);
        if (install.HasValue)
        {
            if (manager.ProcessStatus(@"MiSmartShare\MiSmartShareHost") == "运行中" || manager.ProcessStatus("XiaomiPCManager") == "运行中")
                throw new InvalidOperationException("请先停止独立互联并退出原版管家，再更改驱动。");
            if (install.Value)
            {
                string detail = camera
                    ? "将从原包提取小米虚拟摄像头驱动，以管理员权限加入 Windows 驱动仓库。不启用摄像头，不更改默认视频设备。摄像头协同还需小米虚拟总线。"
                    : cast
                    ? "将从原始管家安装包提取小米虚拟显示和音频驱动，以管理员权限加入 Windows 驱动仓库。不切换当前显示器或音频设备。投屏还需虚拟总线，入库不代表连接成功。"
                    : "请选择原始管家安装包。将以管理员权限安装小米虚拟总线和虚拟 HID 驱动，不改动无线网卡或蓝牙驱动。安装完成后仍需验证平板连接。";
                if (!await Confirm("安装" + title, detail, "选择原包")) return;
            }
            else if (!await Confirm("移除" + title, camera
                ? "仅移除本程序登记且未使用的小米虚拟摄像头驱动包，保留虚拟总线和其他摄像头驱动。"
                : cast
                ? "仅移除本程序登记且未使用的虚拟显示和音频驱动包，不移除虚拟总线或键鼠驱动。"
                : "将移除本程序登记的虚拟总线设备及驱动包。可能影响使用这些驱动的其他功能，系统可能需要重启。", "移除")) return;
            using var package = install.Value ? await ChooseInstaller() : null;
            if (install.Value && package == null) return;
            action.Tag = null;
            action.Content = "重新检查";
            hint.Text = "操作后请重新检查驱动状态。";
            await ManagerRuntime.SetPadDriversAsync(group, package?.FilePath);
        }
        string state = await ManagerRuntime.PadDriverStatusAsync(group);
        hint.Text = state switch
        {
            "missing" when camera => "未安装。可从原始管家安装包提取小米虚拟摄像头驱动包。",
            "installed" when camera => "虚拟摄像头驱动包已入库。请在键鼠共享驱动中核对虚拟总线，再验证视频应用。",
            "in-use" when camera => "检测到小米虚拟摄像头设备。请先结束协同，再重新检查。",
            "missing" when cast => "未安装。可从原始管家安装包提取小米虚拟显示和音频驱动包。",
            "installed" when cast => "虚拟显示和音频驱动包已入库。请在键鼠共享驱动中核对虚拟总线，再验证投屏。",
            "in-use" when cast => "检测到匹配的显示或音频设备。请先结束投屏，再重新检查。",
            "missing" => "未安装。可从原始管家安装包提取小米虚拟总线和虚拟 HID 驱动。",
            "installed" => "小米虚拟总线正常，虚拟 HID 驱动包已入库。连接结果请在键鼠共享页确认。",
            "partial" => "托管驱动不完整。请先移除已登记的部分，再重新安装。",
            "external" => "检测到非托管设备、服务或驱动包，未更改。请在设备管理器核对驱动状态。",
            "changed" => "设备或驱动包与安装记录不符。已停止自动管理，请在设备管理器中检查。",
            "pending" => "驱动包已移除，Windows 仍在清理服务。请稍后再检查，必要时重启电脑。",
            _ => throw new InvalidDataException("无法识别互联驱动状态。")
        };
        action.Tag = state switch { "missing" => true, "installed" or "partial" => false, _ => (bool?)null };
        action.Content = action.Tag switch { true => "安装驱动", false => "移除驱动", _ => "重新检查" };
        if (install == true && state != "installed" || install == false && state is not ("missing" or "pending"))
            throw new InvalidOperationException("驱动状态与请求不符，请检查当前安装。");
    }

    private void SetupShare(object sender, RoutedEventArgs args)
    {
        if (manager.Ready) StartServices(sender, args);
        else Install(sender, args);
    }

    private void ViewFeatures(object sender, RoutedEventArgs args) => OpenTool(ConnectionNav);

    private void ViewTransfers(object sender, RoutedEventArgs args) => OpenTool(ShareNav, PageSection.Tasks);

    private void ManageFeatures(object sender, RoutedEventArgs args)
    {
        FeatureManagement.IsExpanded = true;
        OpenSection((NavigationViewItem)Nav.SettingsItem, PageSection.Modules);
    }

    private async void ExpandModules(Expander sender, ExpanderExpandingEventArgs args)
    {
        if (Settings.Visibility == Visibility.Visible) await Execute(() => ReadFeatures());
    }

    private void ViewClipboard(object sender, RoutedEventArgs args) => OpenClipboard();

    private void ViewReceiver(object sender, RoutedEventArgs args) => OpenReceiverSettings();

    private void OpenReceiverSettings()
    {
        Receiver.IsExpanded = true;
        OpenTool(ShareNav, PageSection.Receiver);
    }

    private async void Refresh(object sender, RoutedEventArgs args) => await Execute(async () =>
    {
        DirectAction.Tag = null;
        DirectAction.Content = "检查规则";
        DirectHint.Text = "能发现设备但无法传输时，检查直连网络入站规则。";
        PadDriversAction.Tag = null;
        PadDriversAction.Content = "检查驱动";
        PadDriversHint.Text = "遇到连接错误 4 时，检查小米虚拟总线和虚拟 HID 驱动。";
        CastDriversAction.Tag = null;
        CastDriversAction.Content = "检查投屏驱动";
        CastDriversHint.Text = "检查镜像和扩展使用的小米虚拟显示和音频驱动包。";
        CameraDriversAction.Tag = null;
        CameraDriversAction.Content = "检查摄像头驱动";
        CameraDriversHint.Text = "检查摄像头协同使用的小米虚拟摄像头驱动包。";
        if (HardwareRows.Visibility != Visibility.Visible) await manager.ConnectAsync();
        if (!loadPending) await LoadPage();
    });
    private async void StartRuntime(object sender, RoutedEventArgs args) => await Execute(async () =>
    {
        if (!manager.OwnsHost)
            await manager.StartShareAsync();
        else if (await Confirm("停止互联", "当前连接和传输会断开。系统服务保持原状。", "停止"))
            await manager.StopShareAsync();
    });

    private async Task SwitchToManager(params string[] arguments)
    {
        if (!await EnsureAccount()) return;
        if (!manager.OwnsHost)
        {
            (await manager.OpenAsync(arguments)).Dispose();
            return;
        }
        if (!await Confirm("切换到小米电脑管家", "原版管家将暂时接管互联和通知。请保持 HyperFluent 运行，从小米电脑管家托盘退出后自动恢复独立互联。若仍有传输或设备协作，将取消切换。", "切换")) return;
        await RequireIdleShare();
        await manager.StopShareAsync();
        try
        {
            toolClient = await manager.OpenAsync(arguments);
        }
        catch (Exception error) when (IsOperationError(error))
        {
            await RestoreIndependentShare();
            throw;
        }
        var queue = DispatcherQueue;
        toolClient.Exited += (_, _) => queue.TryEnqueue(ResumeAfterTools);
        toolClient.EnableRaisingEvents = true;
    }

    private async void ResumeAfterTools()
    {
        if (quitting || Busy.IsActive || toolClient is not { HasExited: true }) return;
        toolClient.Dispose();
        toolClient = null;
        await Execute(RestoreIndependentShare);
    }

    private async Task RestoreIndependentShare()
    {
        if (quitting || Configuring || localView || manager.UseOfficialHost || manager.OwnsHost) return;
        await manager.WaitForShareReleaseAsync();
        if (quitting || manager.OwnsHost) return;
        await manager.StartShareAsync();
        if (manager.Listening)
        {
            Show("已恢复独立互联。", InfoBarSeverity.Success);
            if (!loadPending && (Share.Visibility == Visibility.Visible || Features.Visibility == Visibility.Visible))
                await LoadPage();
            else
            {
                await LoadDevices();
                if (!loadPending && Settings.Visibility == Visibility.Visible && FeatureManagement.IsExpanded)
                    await ReadFeatures();
            }
            if (quickWindow == null) return;
            if (quickFiles != null)
            {
                if (Share.Visibility != Visibility.Visible && pendingFiles == null) await LoadTargets();
                return;
            }
            if (lastDevices == null && quickBody.Children.Contains(quickDevices) && quickPage != "netCollab") await LoadDevices();
            if (quickWindow != null && quickPage != "earphone" &&
                (quickBody.Children.Contains(quickSwitches) || quickBody.Children.Contains(quickSettings)))
                await LoadQuickSettings(quickPage);
        }
    }

    private async Task<bool> EnsureAccount()
    {
        if (!manager.ManagedRuntime) return true;
        await manager.RefreshServicesAsync();
        string state = manager.Services["MiService"];
        if (state == "external") return true;
        if (state == "running")
        {
            if (await ManagerRuntime.ClientsRegisteredAsync()) return true;
            if (!await Confirm("补全小米组件安装信息", "原版管家需要组件版本和路径才能保存隐私选择。将为托管管家和账号服务登记安装信息，需要管理员权限。隐私选择仍由你在原版窗口确认。", "补全")) return false;
            await ManagerRuntime.RegisterClientsAsync();
            return true;
        }
        bool import = !File.Exists(Path.Combine(ManagerRuntime.Managed, "MiService", "MiService.exe"));
        bool reuse = import && Configuring && (setupPackage != null || File.Exists(setup.Source));
        string source = !import ? "" : reuse ? "将从本次配置的安装包提取账号组件。" : "请选择匹配的管家安装包以提取账号组件。";
        if (!await Confirm("启用小米账号服务", source +
            "需要管理员权限登记并启动 MiService。该服务随系统启动，移除后可能需要重启。仅使用互传可取消。", import && !reuse ? "选择安装包" : "启用"))
            return false;
        if (import)
        {
            if (reuse) setupPackage ??= await PrepareInstaller(setup.Source, this);
            using var package = reuse ? null : await ChooseInstaller();
            var selected = reuse ? setupPackage : package;
            if (selected == null) return false;
            SetupStatus.Text = "正在提取小米账号组件…";
            await manager.DeployAccountAsync(selected.FilePath);
        }
        SetupStatus.Text = "正在启动小米账号服务…";
        await manager.ManageAsync("start", "MiService");
        return true;
    }
    private async void OpenFolder(object sender, RoutedEventArgs args) =>
        await Execute(() => manager.InvokeAsync("midrop.downloadFileExplorer", new { }));

    private async Task<string> LoadReceiver()
    {
        var name = await manager.InvokeAsync("midrop.getDeviceName", new { });
        var result = await manager.InvokeAsync("midrop.getDownloadFolder", new { });
        var status = await manager.InvokeAsync("midrop.getDeviceDiscoveryStatus", new { });
        string folder = result.GetProperty("downloadFolder").GetString()!;
        ShareName.Text = name.GetProperty("deviceName").GetString();
        currentScope = status.GetProperty("status").GetInt32();
        Discovery.SelectedIndex = currentScope;
        ReceiveInfo.Text = $"保存位置  ·  {folder}";
        ReceiverOptions.Visibility = Visibility.Visible;
        return folder;
    }

    private async void SaveName(object sender, RoutedEventArgs args) => await Execute(async () =>
    {
        string deviceName = ShareName.Text.Trim();
        if (deviceName.Length == 0)
            throw new InvalidOperationException("互传名称不能为空。");
        await manager.InvokeAsync("midrop.setDeviceName", new { deviceName });
        await LoadReceiver();
        if (ShareName.Text != deviceName)
            throw new InvalidOperationException("名称未生效，已显示当前名称。");
        Show("已更新互传名称。", InfoBarSeverity.Success);
    });

    private async void SaveDiscovery(object sender, SelectionChangedEventArgs args)
    {
        var scope = (ComboBox)sender;
        int selected = scope.SelectedIndex;
        if (selected == currentScope) return;
        await Execute(async () =>
        {
            if (selected == 2 && !await Confirm("允许所有人发现本机", "附近设备可以发现本机并请求发送文件。", "允许"))
                return;
            await manager.InvokeAsync("midrop.switchDeviceDiscoveryStatus", new
            {
                controlCenterStatus = selected == 2, settingPageStatus = selected != 0
            });
            await LoadReceiver();
            await LoadTargets();
            if (currentScope != selected)
                throw new InvalidOperationException("接收范围未生效，已显示当前设置。");
        });
        scope.SelectedIndex = currentScope;
    }

    private async void ChangeFolder(object sender, RoutedEventArgs args) => await Execute(async () =>
    {
        var picker = new FolderPicker { FileTypeFilter = { "*" } };
        WinRT.Interop.InitializeWithWindow.Initialize(picker, handle);
        var selected = await picker.PickSingleFolderAsync();
        if (selected == null) return;
        if (!Directory.Exists(selected.Path))
            throw new IOException("请选择本机可用的文件夹。");
        await manager.InvokeAsync("midrop.setDownloadFolder", new { downloadFolder = selected.Path });
        if (!string.Equals(await LoadReceiver(), selected.Path, StringComparison.OrdinalIgnoreCase))
            Show("保存位置未生效，请核对管家设置。", InfoBarSeverity.Warning);
    });

    private void ArrangeTwoColumns(object sender, SizeChangedEventArgs args) =>
        ArrangeCards((Grid)sender, args.NewSize.Width >= 480 ? 2 : 1);

    private static void ArrangeCards(Grid grid, int columns)
    {
        if (grid.ColumnDefinitions.Count == columns) return;
        grid.ColumnDefinitions.Clear();
        grid.RowDefinitions.Clear();
        for (int column = 0; column < columns; column++) grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (int index = 0; index < grid.Children.Count; index++)
        {
            if (index % columns == 0) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetColumn((FrameworkElement)grid.Children[index], index % columns);
            Grid.SetRow((FrameworkElement)grid.Children[index], index / columns);
        }
    }

    private void AddTools()
    {
        static Button ToolButton(string title, string icon)
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            content.Children.Add(Art.Icon(icon, 24));
            content.Children.Add(new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center });
            var link = new Button { Content = content, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(18, 12, 18, 12) };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(link, title);
            return link;
        }

        foreach (NavigationViewItem page in FeaturesNav.MenuItems)
        {
            var link = ToolButton((string)page.Content, (string)page.Tag);
            link.Click += (_, _) => OpenTool(page);
            ToolLinks.Children.Add(link);
        }
        optionalTools.Add(new OptionalTool(this, "remote_control", "远程控制", "remoteControl"));
        optionalTools.Add(new OptionalTool(this, "replacement_assistant", "换机助手", "replacementAssistant"));
        foreach (var (title, icon, option) in new[] {
            ("小米电脑管家", "apps", ""), ("原版控制中心", "controlCenter", "--open_controlcenter"),
            ("会议助手", "video", "--intent=11"), ("显示设置", "display", "--intent=0"),
            ("电池与性能", "performance", "--intent=18"), ("磁盘清理", "cleanup", "--intent=21"),
            ("启动项管理", "startup", "--intent=23"), ("驱动检查", "drivers", "--scan_driver"),
            ("原版反馈与附件", "chat_more", "--intent=31"), ("管家设置", "settings", "--intent=32") })
        {
            var button = ToolButton(title, icon);
            button.Click += async (_, _) => await Execute(() => option.Length == 0 ? SwitchToManager() : SwitchToManager(option));
            Tools.Children.Add(button);
        }
        FeedbackIdea.Checked += (_, _) => SetFeedbackType(false);
        FeedbackIssue.Checked += (_, _) => SetFeedbackType(true);
        FeedbackCategory.SelectionChanged += (_, _) => SelectFeedbackCategory();
        FeedbackDetail.SelectionChanged += (_, _) => UpdateFeedbackLog();
    }

    private void FilterFeatures(object sender, TextChangedEventArgs args) => ApplyFilter();

    private void ApplyFilter()
    {
        string text = Filter.Text.Trim();
        foreach (Grid row in FeatureRows.Children)
            row.Visibility = ((string)row.Tag).Contains(text, StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ThemeChanged(object sender, SelectionChangedEventArgs args)
    {
        Root.RequestedTheme = (ElementTheme)ThemeChoice.SelectedIndex;
        ApplyTheme();
        Registry.SetValue(Preferences, "Theme", ThemeChoice.SelectedIndex);
    }

    private async Task<bool> Confirm(string title, object text, string action, XamlRoot? owner = null)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = owner ?? quickWindow?.Content.XamlRoot ?? Root.XamlRoot, Title = title, Content = text, PrimaryButtonText = action,
            CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close, RequestedTheme = Root.RequestedTheme
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private async void Uninstall(object sender, RoutedEventArgs args) => await Execute(async () =>
    {
        await manager.CheckRemovalAsync();
        if (!await Confirm("卸载托管运行时", "请选择当初导入的小米电脑管家安装包。将解包到临时目录并逐个比较文件，预览后再确认删除。", "选择原包")) return;
        using var package = await ChooseInstaller();
        if (package == null) return;
        var preview = await ManagerRuntime.PreviewRemovalAsync(package.FilePath);
        int kept = preview.GetProperty("preserved").GetArrayLength();
        int matched = preview.GetProperty("matched").GetInt32();
        if (!await Confirm("确认卸载", $"移除与原包一致的 {matched} 个文件，保留 {kept} 个新增或改动的文件。保留目录位于 {Path.GetDirectoryName(ManagerRuntime.Managed)}。不会删除下载的文件或账号设置。" +
            RuntimeBackupNotice(ManagerRuntime.Managed), "卸载")) return;
        await manager.UninstallAsync(package.FilePath);
        Show("托管运行时已卸载。", InfoBarSeverity.Success);
    });

    private async void Install(object sender, RoutedEventArgs args) => await Execute(async () =>
    {
        using var package = await ChooseInstaller();
        if (package == null) return;
        if (ManagerRuntime.HasOfficialClient || Directory.Exists(ManagerRuntime.Managed))
        {
            string existing = ManagerRuntime.HasOfficialClient ? "已有同版本原版管家" : "托管目录已存在";
            Show($"安装包检查通过：{package.Publisher} · {package.Version}。{existing}，未覆盖任何文件。", InfoBarSeverity.Success);
            return;
        }
        if (await Confirm("导入运行时", $"{package.Publisher} · {package.Version}\n\n将请求管理员权限，将运行时写入 {ManagerRuntime.Managed}。不会注册驱动或系统服务。", "导入"))
        {
            await manager.DeployAsync(package.FilePath);
            Registry.SetValue(Preferences, "RuntimeVersion", ManagerRuntime.Version);
            await RegisterDefaultExtension();
            Show("已导入。请打开管家完成首次设置。", InfoBarSeverity.Success);
        }
    });

    private void SelectFiles(IEnumerable<string> paths, byte[]? png = null)
    {
        var selected = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        SetSelection(selected.Length == 0 ? null : new SendSelection(selected, png));
    }

    private void SetSelection(SendSelection? selection)
    {
        Nav.SelectedItem = ShareNav;
        mainFiles?.CancelScan();
        mainFiles = selection;
        FileTitle.Text = selection == null ? "拖入文件或文件夹" : $"已选择 {selection.Paths.Length} 项";
        FilesText.Text = selection?.Names ?? "按 Ctrl+V 粘贴文件或图片，再选择附近设备。";
        FileStats.Visibility = selection == null ? Visibility.Collapsed : Visibility.Visible;
        if (selection == null) SelectionIcon.Content = Art.Icon("share", 44);
        else selection.ShowSummary(SelectionIcon, FileStats);
        ClearSelection.IsEnabled = selection != null;
        Scroll.ChangeView(null, 0, null, true);
    }

    private void ClearFiles(object sender, RoutedEventArgs args) => SelectFiles([]);

    private void PasteShortcut(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (Configuring) return;
        if (Share.Visibility != Visibility.Visible && !(Home.Visibility == Visibility.Visible && HomeDrop.AllowDrop))
            return;
        if (FocusManager.GetFocusedElement(Root.XamlRoot) is TextBox) return;
        args.Handled = true;
        PasteFileSelection();
    }

    private void PasteFiles(object sender, RoutedEventArgs args) => PasteFileSelection();

    private async void PasteFileSelection(Window? target = null) => await Execute(async () =>
    {
        var paths = System.Windows.Forms.Clipboard.GetFileDropList().Cast<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Length != 0)
        {
            CheckFiles(paths);
            if (target == null) SelectFiles(paths);
            else pendingFiles = new SendSelection(paths);
            return;
        }
        using var image = System.Windows.Forms.Clipboard.GetImage();
        if (image == null)
        {
            Show("请先复制文件、文件夹或图片。", InfoBarSeverity.Informational);
            return;
        }
        string name = $"剪贴板图片-{DateTime.Now:yyyyMMdd-HHmmss-fff}.png";
        using var stream = new MemoryStream();
        await Task.Run(() => image.Save(stream, System.Drawing.Imaging.ImageFormat.Png));
        if (target != null)
        {
            if (target == quickWindow) pendingFiles = new SendSelection([name], stream.ToArray());
            return;
        }
        SelectFiles([name], stream.ToArray());
        FileTitle.Text = $"剪贴板图片 · {image.Width} × {image.Height}";
    });

    private async void PickFiles(SplitButton sender, SplitButtonClickEventArgs args) => await Execute(PickFilesAsync);

    private async void ChooseFiles(object sender, RoutedEventArgs args) => await Execute(PickFilesAsync);

    private async Task PickFilesAsync()
    {
        var picker = new FileOpenPicker { FileTypeFilter = { "*" } };
        WinRT.Interop.InitializeWithWindow.Initialize(picker, handle);
        var picked = await picker.PickMultipleFilesAsync();
        if (picked.Count > 0) SelectFiles(picked.Select(file => file.Path));
    }

    private async void ChooseFolder(object sender, RoutedEventArgs args) => await Execute(async () =>
    {
        var picker = new FolderPicker { FileTypeFilter = { "*" } };
        WinRT.Interop.InitializeWithWindow.Initialize(picker, handle);
        var folder = await picker.PickSingleFolderAsync();
        if (folder != null) SelectFiles([folder.Path]);
    });

    private void DragFiles(object sender, DragEventArgs args)
    {
        if (args.DataView.Contains(StandardDataFormats.StorageItems))
            args.AcceptedOperation = DataPackageOperation.Copy;
    }

    private async void DropFiles(object sender, DragEventArgs args) =>
        await Execute(async () => SelectFiles((await args.DataView.GetStorageItemsAsync()).Select(item => item.Path)));

    private void FindDevices(object sender, RoutedEventArgs args) => Nav.SelectedItem = ShareNav;

    private async Task LoadTargets(bool readRadios = true)
    {
        DeviceList.Children.Clear();
        quickTargets.Children.Clear();
        void Report(string text) => quickHint.Text = DeviceHint.Text = text;
        DeviceHint.Text = "正在获取附近设备…";
        var feature = await manager.InvokeAsync("featureSettings.getFeature", new { feature = "miDrop" });
        var module = feature.GetProperty("feature");
        bool enabled = module.GetProperty("enabled").GetBoolean();
        if (Share.Visibility == Visibility.Visible)
        {
            Receiver.IsEnabled = enabled;
            ShareModule.Children.Clear();
            ShareModule.Children.Add(ModuleRow("miDrop", module, actual =>
            {
                Receiver.IsEnabled = actual;
                if (Share.Visibility == Visibility.Visible) loadPending = true;
            }));
        }
        if (!enabled)
        {
            Report("小米互传已关闭，请在「工具 → 小米互传」中启用。");
            return;
        }
        if (readRadios) await ReadRadios();
        if (!RadiosReady)
        {
            Report(RadioHint);
            if (RadioOff || radioIssue != null)
            {
                DeviceList.Children.Add(RadioAction());
                if (quickFiles != null) quickTargets.Children.Add(RadioAction());
            }
            return;
        }
        var result = await manager.InvokeAsync("midrop.getCachedDeviceList", new { });
        if (!RadiosReady) return;
        foreach (var device in result.GetProperty("devices").EnumerateArray())
        {
            if (device.TryGetProperty("offline", out var offline) && offline.ValueKind == JsonValueKind.True)
                continue;
            uint id = uint.Parse(device.GetProperty("id").ToString());
            string name = device.GetProperty("name").GetString()!;
            string icon = new DeviceEntry(device).Find("deviceType") switch
            {
                "0" or "5" => "laptop", "1" or "3" => "phone", "2" or "4" => "tablet", _ => "devices"
            };
            Button Target(SendSelection? selection)
            {
                var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
                content.Children.Add(Art.Icon(icon, 30));
                content.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center });
                var target = new Button { Content = content, HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(18, 14, 18, 14) };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(target, $"发送到 {name}");
                target.Click += async (_, _) => await Execute(() => SendFiles(id, name, selection));
                return target;
            }
            DeviceList.Children.Add(Target(null));
            if (quickFiles != null) quickTargets.Children.Add(Target(quickFiles));
        }
        var discovery = await manager.InvokeAsync("midrop.getDeviceDiscoveryStatus", new { });
        if (!RadiosReady) return;
        int scope = discovery.GetProperty("status").GetInt32();
        string range = scope switch { 0 => "接收已关闭", 1 => "仅接收同账号文件", 2 => "允许所有人发送", _ => $"接收范围未知 ({scope})" };
        Report($"{range}  ·  " + (DeviceList.Children.Count == 0
            ? "暂无接收方。请在对方设备上打开小米互传。" : "点击设备发送文件"));
    }

    private static void CheckFiles(IReadOnlyList<string> files)
    {
        if (files.Count == 0)
            throw new InvalidOperationException("请先选择文件或文件夹。");
        foreach (var path in files)
            if (!Path.IsPathFullyQualified(path) || path.Contains('|') || !Path.Exists(path))
                throw new IOException($"所选项目没有可用的本地路径 {path}");
    }

    private async Task SendFiles(uint id, string name, SendSelection? quickSelection)
    {
        if (creatingSend != null)
            throw new InvalidOperationException($"正在为{creatingSend.Name}创建传输任务，请稍后再试。");
        if (quickSelection == null && mainFiles == null)
        {
            await PickFilesAsync();
            if (mainFiles == null) return;
        }
        var selected = quickSelection ?? mainFiles!;
        var selection = selected.Paths.Select(Path.TrimEndingDirectorySeparator).ToArray();
        var png = selected.Png;
        if (png == null) CheckFiles(selection);
        else if (!manager.Listening) throw new InvalidOperationException("请启动独立互联后再发送剪贴板图片。");
        bool differentParents = selection.Select(Path.GetDirectoryName).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any();
        bool hasFolder = png == null && selection.Any(Directory.Exists);
        string summary = $"共 {selection.Length} 项\n" + string.Join('\n', selection.Select(path =>
            differentParents || Path.GetFileName(path).Length == 0 ? path : Path.GetFileName(path)));
        var pack = new CheckBox { Content = "打包为 ZIP，保留文件夹层级", IsChecked = differentParents, IsEnabled = !differentParents };
        object content = summary;
        if (png != null)
        {
            var preview = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage { DecodePixelWidth = 480 };
            using var stream = new MemoryStream(png).AsRandomAccessStream();
            await preview.SetSourceAsync(stream);
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(new Image { Source = preview, MaxHeight = 220, Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform });
            panel.Children.Add(new TextBlock { Text = selection[0], TextWrapping = TextWrapping.Wrap });
            content = panel;
        }
        else if (differentParents || hasFolder)
        {
            if (differentParents && !manager.Listening)
                throw new InvalidOperationException("原版互传不支持跨目录选择，请分开发送或使用独立互联打包发送。");
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(new TextBlock { Text = summary, TextWrapping = TextWrapping.Wrap });
            if (manager.Listening) panel.Children.Add(pack);
            panel.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Style = (Style)Root.Resources["Detail"],
                Text = differentParents ? "来自不同目录的项目将合并为一个 ZIP，接收后解压查看。" :
                    "直接发送时，接收设备可能把子文件放在同一目录。" });
            content = panel;
        }
        if (!await Confirm($"发送到 {name}", content, "发送", quickSelection == null ? Root.XamlRoot : quickScroll.XamlRoot)) return;
        string? staged = null;
        if (png != null)
            staged = await SendArchive.WriteImageAsync(selection[0], png);
        else if (pack.IsChecked == true)
        {
            staged = await PackSelection(selection);
            if (staged == null) return;
        }
        if (staged != null)
        {
            selection = [staged];
            pendingTransfers.Add(staged, (id.ToString(), null));
        }
        var creation = new SendCreation(id.ToString(), name, selected, staged,
            !hasFolder && selection.Length == 1 ? selection[0] : null);
        bool submitted = false;
        try
        {
            CheckFiles(selection);
            if (!RadiosReady) throw new InvalidOperationException(RadioHint);
            if (staged != null && !manager.Listening) throw new InvalidOperationException("独立互联已停止，未发送临时文件。");
            var parameters = new { deviceId = id.ToString(), files = selection,
                selectedParentDir = Path.GetDirectoryName(selection[0]) ?? string.Empty, type = 3 };
            SendStatus.IsOpen = false;
            if (quickSelection != null)
            {
                HashSet<int>? existing = null;
                if (!manager.Listening)
                {
                    var before = await manager.InvokeAsync("midrop.task.status.get", new { });
                    existing = before.GetProperty("statuses").EnumerateArray()
                        .Where(item => item.GetProperty("deviceId").ToString() == creation.Device)
                        .Select(item => item.GetProperty("taskId").GetInt32()).ToHashSet();
                }
                if (quickFiles != quickSelection) return;
                BeginQuickSend(creation, existing);
            }
            if (manager.Listening)
            {
                creatingSend = creation;
                await manager.InvokeSessionAsync("midrop.createSendTask", parameters, () => creatingSend == creation);
            }
            else await manager.InvokeAsync("midrop.createSendTask", parameters);
            submitted = true;
        }
        finally
        {
            if (!submitted && creatingSend == creation) creatingSend = null;
            if (!submitted && quickSend?.Creation == creation)
                quickSend.Finish("未能确认发送状态，请核对任务后再试。");
            if (!submitted && staged != null && pendingTransfers.TryGetValue(staged, out var entry) && entry.Task == null)
                RemoveStagedFile(staged);
        }
        if (quickSelection == null && png != null && mainFiles == selected) SelectFiles([]);
        if (creatingSend == creation) _ = WaitForCreation(creation);
        else if (quickSend is { Existing: not null } send && send.Creation == creation) _ = FollowOfficialSend(send);
        else if (!manager.Listening && quickSelection == null) Show("已请求创建任务，请在传输任务中核对结果。");
        await LoadTasks();
    }

    private async Task<string?> PackSelection(string[] selection)
    {
        using var cancel = new CancellationTokenSource();
        var progress = new ContentDialog
        {
            XamlRoot = quickWindow?.Content.XamlRoot ?? Root.XamlRoot, Title = "正在打包文件",
            Content = new ProgressBar { IsIndeterminate = true }, CloseButtonText = "取消", RequestedTheme = Root.RequestedTheme
        };
        progress.Closing += (_, _) => cancel.Cancel();
        var owner = quickWindow ?? this;
        void CancelOnClose(object sender, WindowEventArgs args) => cancel.Cancel();
        owner.Closed += CancelOnClose;
        var dialog = progress.ShowAsync();
        try
        {
            string archive = await Task.Run(() => SendArchive.CreateAsync(selection, cancel.Token));
            if (!cancel.IsCancellationRequested) return archive;
            SendArchive.Remove(archive);
            return null;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            owner.Closed -= CancelOnClose;
            if (!cancel.IsCancellationRequested) progress.Hide();
            await dialog;
        }
    }

    private readonly Dictionary<string, (string Device, int? Task)> pendingTransfers = new(StringComparer.OrdinalIgnoreCase);

    private void FinishStagedFile(string device, int taskId)
    {
        foreach (var entry in pendingTransfers)
            if (entry.Value == (device, taskId)) RemoveStagedFile(entry.Key);
    }

    private void ClearStagedFiles()
    {
        foreach (string path in pendingTransfers.Keys) RemoveStagedFile(path);
    }

    private void RemoveStagedFile(string path)
    {
        try
        {
            SendArchive.Remove(path);
            pendingTransfers.Remove(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Show($"临时文件未能清理：{path}。{error.Message}", InfoBarSeverity.Warning);
        }
    }

    private static string TransferFailure(int code)
    {
        string cause = code switch
        {
            1 => "接收方存储空间不足",
            2 => "文件已更改",
            3 => "无法打开文件",
            5 => "文件名过长",
            6 => "蓝牙异常",
            101 or 102 or 202 or 402 or 403 => "网络异常",
            103 or 104 => "传输通道被占用",
            105 => "请检查对方设备的 Wi-Fi 连接",
            301 => "其他业务正在使用互传通道",
            302 => "对方设备忙",
            404 => "传输失败，请检查双方 Wi-Fi 和热点占用后重试",
            _ => "传输失败"
        };
        return $"{cause}  ·  错误 {code}";
    }

    private async Task<ModuleChoice[]> ReadFeatures(bool overview = false)
    {
        if (!overview) FeatureRows.Children.Clear();
        var features = await ReadModuleChoices();
        int enabled = features.Count(item => item.Enabled);
        void UpdateCount() => HomeFeatures.Text = $"已启用 {enabled} / {features.Length} 项";
        UpdateCount();
        if (overview) return features;
        foreach (var feature in features.OrderByDescending(item => item.Key == "miDrop"))
        {
            string key = feature.Key;
            bool active = feature.Enabled;
            FeatureRows.Children.Add(SwitchRow(feature.Name, feature.Detail, active, async value =>
            {
                await SetModule(key, value);
                var updated = await manager.InvokeAsync("featureSettings.getFeature", new { feature = key });
                bool actual = updated.GetProperty("feature").GetProperty("enabled").GetBoolean();
                if (key == "powerSavingMode") SetSharePreference(actual);
                if (actual != active)
                {
                    enabled += actual ? 1 : -1;
                    active = actual;
                    UpdateCount();
                    await RefreshQuickModules([key]);
                }
                return actual;
            }, Art.ModuleIcon(key)));
        }
        ApplyFilter();
        return features;
    }
}
