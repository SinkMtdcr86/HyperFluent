using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Windowing;
using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Text.Json;
using Forms = System.Windows.Forms;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private readonly Forms.NotifyIcon tray = new() { Text = "HyperFluent" };
    private readonly Forms.NotifyIcon clipboardTray = new() { Text = "跨设备剪贴板 · HyperFluent" };
    private static bool ShowClipboardTray => Registry.GetValue(Preferences, "ClipboardTray", null) is null or 1;
    private static bool DoubleClickOpensWindow => Registry.GetValue(Preferences, "TrayDoubleClick", null) is null or 1;
    private readonly DispatcherTimer trayClick = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private long trayDoubleClickTime;
    private readonly DispatcherTimer changes = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly DispatcherTimer loginWait = new() { Interval = TimeSpan.FromSeconds(2) };
    private long loginDeadline;
    private JsonElement? liveDevices;
    private JsonElement? liveConnections;
    private JsonElement? livePins;
    private bool refreshBatteries;
    private bool refreshConnectionSettings;
    private bool refreshClipboardSwitch;
    private bool refreshDeviceCatalog;
    private bool refreshTargets;
    private bool refreshTasks;
    private bool background;
    private bool loginSession;
    private bool quitting;
    private SendSelection? pendingFiles;

    private static bool EventFlag(JsonElement data, string key) => data.TryGetProperty(key, out var value) &&
        (bool.TryParse(value.ToString(), out bool flag) ? flag : int.TryParse(value.ToString(), out int number) && number != 0);

    private async Task RequireIdleShare()
    {
        var tasks = await manager.InvokeSessionAsync("midrop.task.status.get", new { }, () => manager.Listening);
        if (FileAccessPending) throw new InvalidOperationException("请先处理跨设备文件访问请求，再试一次。");
        if (phoneCalls.Count != 0) throw new InvalidOperationException("请先结束通话，再试一次。");
        if (EarphoneBusy) throw new InvalidOperationException("请先完成耳机操作，再试一次。");
        if (creatingSend != null || requests.Count != 0 || touchPrompt != null || padDrag != null ||
            screens.Count != 0 || sharedMouse.Count != 0 || pendingActions.Count != 0 ||
            lastDevices?.EnumerateArray().Any(item => new DeviceEntry(item).TelevisionConnected) == true ||
            CameraBusy || manager.ClipboardBusy || clipboardTransfers.Count != 0 || tasks.GetProperty("statuses").EnumerateArray()
                .Where(item => !item.TryGetProperty("event", out var source) || source.GetString() != "taskArrived")
                .Any(item => item.GetProperty("state").GetInt32() is < 6 or > 12))
            throw new InvalidOperationException("请先处理接收请求，结束传输、投屏、键鼠共享、摄像头协同和剪贴板操作后再试。");
    }

    private void CloseIfIdle()
    {
        if (!quitting && !AppWindow.IsVisible && quickWindow == null && clipboard == null && exitPrompt == null &&
            !((loginSession || background) && (manager.Listening || loginWait.IsEnabled || toolClient != null))) Close();
    }

    private Window? trayMenuHost;

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint window);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(nint window);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint insertAfter, int x, int y, int width, int height, uint flags);

    private const nint WindowTop = 0;
    private const nint WindowTopmost = -1;
    private const nint WindowNotTopmost = -2;
    private const uint SetWindowPosNoMove = 0x0002;
    private const uint SetWindowPosNoSize = 0x0001;
    private const uint SetWindowPosShowWindow = 0x0040;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern nint SetWindowLongPtr(nint window, int index, nint value);

    [DllImport("user32.dll")]
    private static extern bool SetLayeredWindowAttributes(nint window, uint color, byte alpha, uint flags);

    private void ShowTrayMenu(bool clipboard = false)
    {
        if (trayMenuHost != null) return;
        var anchor = new Grid { RequestedTheme = Root.RequestedTheme };
        var host = new Window { Content = anchor };
        trayMenuHost = host;
        var presenter = (OverlappedPresenter)host.AppWindow.Presenter;
        presenter.IsResizable = presenter.IsMaximizable = presenter.IsMinimizable = false;
        presenter.IsAlwaysOnTop = true;
        presenter.SetBorderAndTitleBar(false, false);
        host.AppWindow.IsShownInSwitchers = false;
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(host);
        const int extendedStyle = -20, layered = 0x80000, useAlpha = 2;
        var style = GetWindowLongPtr(hwnd, extendedStyle);
        if ((SetWindowLongPtr(hwnd, extendedStyle, style | layered) == 0 && Marshal.GetLastWin32Error() != 0) ||
            !SetLayeredWindowAttributes(hwnd, 0, 0, useAlpha))
        {
            host.Close();
            trayMenuHost = null;
            Show("无法创建托盘菜单窗口。", InfoBarSeverity.Error);
            return;
        }
        var cursor = Forms.Cursor.Position;
        var area = DisplayArea.GetFromPoint(new Windows.Graphics.PointInt32(cursor.X, cursor.Y), DisplayAreaFallback.Primary).WorkArea;
        host.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(
            Math.Clamp(cursor.X, area.X, area.X + area.Width - 1),
            Math.Clamp(cursor.Y, area.Y, area.Y + area.Height - 1), 1, 1));
        var menu = new MenuFlyout { ShouldConstrainToRootBounds = false };
        Action? selected = null;
        void Add(string text, string glyph, Action invoke)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
            item.Click += (_, _) => selected = invoke;
            menu.Items.Add(item);
        }
        if (clipboard)
        {
            Add("打开剪贴板", "\uE8C8", () => OpenClipboard());
            Add("剪贴板设置", "\uE713", ViewClipboardSettings);
            menu.Items.Add(new MenuFlyoutSeparator());
        }
        Add("打开 HyperFluent", "\uE80F", () => ShowTrayMainWindow());
        Add("设置", "\uE713", () => ShowTrayMainWindow(settings: true));
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("退出", "\uE8BB", RequestTrayExit);
        host.Closed += (_, _) => trayMenuHost = null;
        host.Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated) menu.Hide();
        };
        menu.Closed += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (trayMenuHost != host) return;
            host.Close();
            selected?.Invoke();
        });
        anchor.Loaded += (_, _) =>
        {
            SetForegroundWindow(hwnd);
            menu.ShowAt(anchor, new Windows.Foundation.Point(0, 0));
        };
        host.Activate();
    }

    private void ApplyTheme()
    {
        bool dark = Root.ActualTheme == ElementTheme.Dark;
        var theme = dark ? TitleBarTheme.Dark : TitleBarTheme.Light;
        AppWindow.TitleBar.PreferredTheme = theme;
        void UpdateWindow(Window? window)
        {
            if (window == null) return;
            ((FrameworkElement)window.Content).RequestedTheme = Root.RequestedTheme;
            window.AppWindow.TitleBar.PreferredTheme = theme;
        }
        UpdateWindow(quickWindow);
        UpdateWindow(clipboard);
        UpdateWindow(exitPrompt);
        if (notificationWindow != null) ((FrameworkElement)notificationWindow.Content).RequestedTheme = Root.RequestedTheme;
        UpdateWindow(trayMenuHost);
    }

    private void ConfigureBackground()
    {
        tray.MouseUp += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Right) ShowTrayMenu();
        };
        Root.ActualThemeChanged += (_, _) => ApplyTheme();
        tray.Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        clipboardTray.Icon = new System.Drawing.Icon(Path.Combine(AppContext.BaseDirectory, "Assets", "Clipboard.ico"));
        clipboardTray.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left) OpenClipboard();
            else if (args.Button == Forms.MouseButtons.Right) ShowTrayMenu(clipboard: true);
        };
        bool hideQuickOnClick = false;
        tray.MouseDown += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left && Environment.TickCount64 - trayDoubleClickTime >= 300 && !trayClick.IsEnabled)
            {
                hideQuickOnClick = quickWindow is { } window && GetForegroundWindow() == WinRT.Interop.WindowNative.GetWindowHandle(window)
                    || Environment.TickCount64 - quickDismissedAt <= 200 && Forms.Cursor.Position == quickDismissedPoint;
                quickDismissedAt = 0;
                trayClick.Start();
            }
        };
        tray.MouseDoubleClick += (_, args) =>
        {
            if (args.Button != Forms.MouseButtons.Left) return;
            trayClick.Stop();
            trayDoubleClickTime = Environment.TickCount64;
            if (DoubleClickOpensWindow) ShowTrayMainWindow();
        };
        trayClick.Tick += (_, _) =>
        {
            trayClick.Stop();
            if (!tray.Visible) return;
            if (quickFiles != null || quickWindow != null && !CanDismissQuick) ActivateQuickWindow();
            else if (hideQuickOnClick) quickWindow?.Close();
            else if (quickWindow != null) ActivateQuickWindow();
            else ShowQuickWindow(null);
        };
        toastTimer.Tick += TickToasts;
        osdTimer.Tick += CheckLockKeys;
        AppWindow.Closing += async (_, args) =>
        {
            if (!Configuring && !quitting && background && (manager.Listening || loginWait.IsEnabled || toolClient != null))
            {
                args.Cancel = true;
                AppWindow.Hide();
            }
            else if (optionalTools.Any(tool => tool.Downloading))
            {
                args.Cancel = true;
                if (closingTools) return;
                await StopToolDownloads();
                Close();
            }
        };
        Closed += (_, _) =>
        {
            setupPackage?.Dispose();
            quitting = true;
            StopSharePower();
            ResetRadios();
            exitPrompt?.Close();
            toolClient?.Dispose();
            toolClient = null;
            loginWait.Stop();
            osdTimer.Stop();
            StopFnKWatcher();
            osdWindow?.Close();
            ClearDesktopNotices();
            ClearEarphones();
            ClearPhoneCalls();
            ClearFileNotices();
            ClearContinuityNotices();
            notificationWindow?.Close();
            DismissEdge(false);
            ClearClipboardTransfers();
            EndVerification();
            pendingActions.Clear();
            rings.Clear();
            mainFiles?.CancelScan();
            clipboard?.Close();
            quickWindow?.Close();
            changes.Stop();
            manager.CloseEvents();
            creatingSend = null;
            ClearStagedFiles();
            clipboardTray.Icon?.Dispose();
            clipboardTray.Dispose();
            trayClick.Stop();
            tray.Icon?.Dispose();
            tray.Dispose();
            trayMenuHost?.Close();
        };
        var queue = DispatcherQueue;
        deviceSearch.Tick += DeviceSearchElapsed;
        manager.ListeningStarted += RestoreHotspotRequest;
        manager.ListeningStarted += StartSharePower;
        manager.Received += message =>
        {
            string method = message.GetProperty("method").GetString()!;
            if (method.StartsWith("smartshare.relayBox.event.", StringComparison.Ordinal))
            {
                if (method.EndsWith("clipboardSync.showClipboardWindow", StringComparison.OrdinalIgnoreCase))
                    queue.TryEnqueue(() => { if (manager.Listening) OpenClipboard(shortcut: true); });
                else if (method == "smartshare.relayBox.event.closeAllMsg")
                    queue.TryEnqueue(CloseClipboardMessages);
                else if (method is "smartshare.relayBox.event.showClipBoardMsg" or "smartshare.relayBox.event.showSmartClipBoardMsg")
                {
                    var data = message.GetProperty("params");
                    string content = data.GetProperty("message").GetString()!;
                    bool pad = EventFlag(data, "isPad");
                    queue.TryEnqueue(() =>
                    {
                        if (manager.Listening && !quitting)
                            ShowClipboardMessage(content, pad, method == "smartshare.relayBox.event.showSmartClipBoardMsg");
                    });
                }
                else if (method.StartsWith("smartshare.relayBox.event.clipboardSync.", StringComparison.Ordinal))
                    ReceiveClipboardTransfer(queue, method, message.GetProperty("params"));
                return;
            }
            const string desktopPrefix = "smartshare.desktop.event.";
            if (method.StartsWith(desktopPrefix, StringComparison.Ordinal) && method != desktopPrefix + "deviceScreenShareOpened")
            {
                message.TryGetProperty("params", out var notice);
                if (notice.ValueKind == JsonValueKind.Object && EventFlag(notice, "subscribed")) return;
                queue.TryEnqueue(() =>
                {
                    if (!quitting && manager.Listening) DesktopEvent(method[desktopPrefix.Length..], notice);
                });
                return;
            }
            if (method == "smartshare.lowPowerNotification.event.lyraChannelDisconnected")
            {
                long version = Interlocked.Increment(ref powerNoticeVersion);
                queue.TryEnqueue(() => ReceivePowerNotice(method, default, version));
                return;
            }
            if (method is "smartshare.hwRadio.event.stateChange" or "smartshare.hwRadio.event.repairFailed"
                or "smartshare.midrop.event.hwRadioStateChanged")
            {
                message.TryGetProperty("params", out var radio);
                queue.TryEnqueue(() =>
                {
                    if (manager.Listening && !quitting) ReceiveRadioEvent(method, radio);
                });
                return;
            }
            var parameters = message.GetProperty("params");
            if (method == "smartshare.power.event.powerSaveModeChanged")
            {
                if (parameters.ValueKind != JsonValueKind.Object || EventFlag(parameters, "subscribed") ||
                    !parameters.TryGetProperty("powerSaveMode", out var value) ||
                    value.ToString() is not ("1" or "0") && !bool.TryParse(value.ToString(), out _)) return;
                var session = sharePower;
                queue.TryEnqueue(() =>
                {
                    if (session == null || session != sharePower || quitting || !manager.Listening) return;
                    SetSharePreference(EventFlag(parameters, "powerSaveMode"));
                    refreshConnectionSettings = true;
                    if (!changes.IsEnabled) changes.Start();
                });
                return;
            }
            const string earphonePrefix = "smartshare.earphone.event.";
            if (method.StartsWith(earphonePrefix, StringComparison.Ordinal))
            {
                string operation = method[earphonePrefix.Length..];
                queue.TryEnqueue(() =>
                {
                    if (!quitting && manager.Listening) ReceiveEarphone(operation, parameters);
                });
                return;
            }
            const string phonePrefix = "smartshare.telephoneCooperation.event.";
            if (method.StartsWith(phonePrefix, StringComparison.Ordinal))
            {
                ReceivePhoneEvent(queue, method[phonePrefix.Length..], parameters);
                return;
            }
            const string filePrefix = "smartshare.distributedFile.event.";
            if (method.StartsWith(filePrefix, StringComparison.Ordinal))
            {
                ReceiveFileNotice(queue, method[filePrefix.Length..], parameters);
                return;
            }
            if (method is "smartshare.handoff.event.preemtFailed" or "smartshare.audioShare.event.showAudioMsg"
                or "smartshare.audioShare.event.closeAudioMsg" or "smartshare.nfcShare.event.arrived"
                or "smartshare.nfcShare.event.failed" or "smartshare.nfcShare.event.succeeded" ||
                method.StartsWith("smartshare.padshare.event.dragdrop.", StringComparison.Ordinal))
            {
                ReceiveContinuityNotice(queue, method, parameters);
                return;
            }
            if (method == "smartshare.midrop.event.createSendTaskResult")
            {
                var creation = creatingSend;
                var result = SendResult.Read(parameters);
                queue.TryEnqueue(() =>
                {
                    if (manager.Listening && creation != null && creatingSend == creation)
                        ReceiveSendResult(creation, result);
                });
                return;
            }
            const string cameraPrefix = "smartshare.cameraCooperation.event.";
            if (method.StartsWith(cameraPrefix, StringComparison.Ordinal))
            {
                var cameraUpdate = CameraUpdate.Read(parameters);
                queue.TryEnqueue(() =>
                {
                    if (manager.Listening) ReceiveCameraEvent(method[cameraPrefix.Length..], cameraUpdate);
                });
                return;
            }
            if (method is "smartshare.lowPowerNotification.event.arrived"
                or "smartshare.lowPowerNotification.event.powerSavingModeActivated")
            {
                if (parameters.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("手机低电量通知缺少设备信息。");
                long version = Interlocked.Increment(ref powerNoticeVersion);
                queue.TryEnqueue(() => ReceivePowerNotice(method, parameters, version));
                return;
            }
            if (method.StartsWith("smartshare.miracast.event.", StringComparison.Ordinal))
            {
                queue.TryEnqueue(() =>
                {
                    if (manager.Listening) ReceiveTelevisionEvent(method, parameters);
                });
                return;
            }
            if (method.StartsWith("smartshare.netcollab.event.", StringComparison.Ordinal)
                && method != "smartshare.netcollab.event.autoConnectCarChanged")
            {
                if (parameters.ValueKind != JsonValueKind.Object) throw new InvalidDataException("网络协同事件缺少参数。");
                queue.TryEnqueue(() =>
                {
                    if (manager.Listening) ReceiveNetworkNotice(method, parameters);
                });
                return;
            }
            if (method.StartsWith("smartshare.padshare.event.", StringComparison.Ordinal) ||
                method == desktopPrefix + "deviceScreenShareOpened" ||
                method.StartsWith("smartshare.deviceRing.event.", StringComparison.Ordinal) ||
                method == "smartshare.deviceInfo.event.phoneBatteryLevelResult")
            {
                queue.TryEnqueue(() =>
                {
                    if (!quitting && manager.Listening) UpdateCollaboration(method, parameters);
                });
                return;
            }
            if (method is "smartshare.devicepin.event.pinnedDevicesChanged" or "smartshare.deviceInfo.event.updateBatteryLevel"
                or "smartshare.netcollab.event.autoConnectCarChanged")
            {
                if (parameters.TryGetProperty("subscribed", out var subscribed) && subscribed.ValueKind == JsonValueKind.True) return;
                queue.TryEnqueue(() =>
                {
                    if (!manager.Listening) return;
                    if (method == "smartshare.devicepin.event.pinnedDevicesChanged") livePins = parameters;
                    else if (method == "smartshare.netcollab.event.autoConnectCarChanged") refreshConnectionSettings = true;
                    else refreshBatteries = true;
                    if (!changes.IsEnabled) changes.Start();
                });
                return;
            }
            if (method is "smartshare.midrop.event.hideAllTips" or "smartshare.midrop.event.notStartedTaskRemoved")
            {
                var removed = method.EndsWith("notStartedTaskRemoved", StringComparison.Ordinal)
                    ? new DeviceEntry(parameters.GetProperty("device")).Aliases.ToArray() : null;
                queue.TryEnqueue(() => { if (manager.Listening) RemoveReceiveNotices(removed); });
                return;
            }
            Incoming? request = method == "smartshare.midrop.event.taskArrived"
                ? Incoming.Parse(parameters.GetProperty("task"), parameters.TryGetProperty("device", out var sender)
                    ? new DeviceEntry(sender).Find("name", "podName", "modelName") : null) : null;
            JsonElement? devices = method is "smartshare.connection.event.deviceListGetResult" or "smartshare.deviceCenter.event.devicesChanged"
                ? parameters.GetProperty("devices") : null;
            var update = TransferUpdate.Parse(method, parameters);
            queue.TryEnqueue(() => ReceiveEvent(method, request, devices, update));
        };
        manager.EventError += error => queue.TryEnqueue(() =>
        {
            Show($"互联回调异常 · {error}", InfoBarSeverity.Warning);
            if (!AppWindow.IsVisible) ShowToast(null, "connection", "互联回调异常", error, 5, ViewComponents);
        });
        manager.HostExited += code => queue.TryEnqueue(() =>
        {
            if (manager.OwnsHost) return;
            StopSharePower();
            ResetRadios();
            Interlocked.Increment(ref powerNoticeVersion);
            DismissToast(powerNotice);
            powerNotice = null;
            ClearHotspotRequest();
            ClearDesktopNotices();
            ClearEarphones();
            ClearPhoneCalls();
            ClearFileNotices();
            ClearContinuityNotices();
            ResetCameras();
            DismissToast(carPrompt);
            carPrompt = null;
            ClearClipboardTransfers();
            clipboard?.Close();
            manager.CloseEvents();
            changes.Stop();
            liveDevices = null;
            liveConnections = null;
            lastDevices = null;
            livePins = pinnedDevices = null;
            signedIn = null;
            SetLoginHealth(null);
            RemoveReceiveNotices(null);
            refreshBatteries = false;
            refreshConnectionSettings = false;
            refreshClipboardSwitch = false;
            refreshDeviceCatalog = false;
            DismissEdge(false);
            castPicker?.Hide();
            castPicker = null;
            EndVerification();
            screens.Clear();
            cancelledDesktopOpens.Clear();
            readingDesktop = null;
            sharedMouse.Clear();
            pendingActions.Clear();
            batteries.Clear();
            hotspots.Clear();
            hotspotChanges.Clear();
            rings.Clear();
            refreshTasks = refreshTargets = false;
            taskDetails.Clear();
            transferFacts.Clear();
            removedTransfers.Clear();
            creatingSend = null;
            SendStatus.IsOpen = false;
            ClearStagedFiles();
            requests.Clear();
            Requests.Children.Clear();
            DeviceList.Children.Clear();
            ShareModule.Children.Clear();
            quickTargets.Children.Clear();
            quickHint.Text = "互联已停止。";
            if (quickSend is { Finished: false }) quickSend.Finish("互联已停止，无法继续获取进度。");
            Tasks.Children.Clear();
            TaskHeading.Visibility = Visibility.Collapsed;
            DeviceCards.Children.Clear();
            HomeCards.Children.Clear();
            FeatureDevices.Children.Clear();
            quickDevices.Children.Clear();
            HomeDevices.Text = HomeTasks.Text = HomeFeatures.Text = "";
            SettingRows.Children.Clear();
            FeatureRows.Children.Clear();
            ReceiverOptions.Visibility = Visibility.Collapsed;
            ReceiveInfo.Text = "读取本机互传名称和保存位置。";
            DevicesHint.Text = DeviceHint.Text = "互联已停止。";
            if (code != 0) Show($"互联宿主退出，退出码 0x{code:X8}。", InfoBarSeverity.Error);
            UpdateDashboard();
        });
        changes.Tick += RefreshChanges;
        loginWait.Tick += CheckLoginServices;
    }

    private static void PromoteTrayIcons()
    {
        using var settings = Registry.CurrentUser.OpenSubKey(@"Control Panel\NotifyIconSettings", writable: true);
        if (settings == null) return;
        foreach (var name in settings.GetSubKeyNames())
        {
            using var icon = settings.OpenSubKey(name);
            if (icon?.GetValue("ExecutablePath") is not string path || icon.GetValue("IsPromoted") != null) continue;
            path = path.Replace("{6D809377-6AF0-444B-8957-A3773F02200E}", Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), StringComparison.OrdinalIgnoreCase);
            if (!string.Equals(path, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) continue;
            using var target = settings.OpenSubKey(name, writable: true);
            target?.SetValue("IsPromoted", 1, RegistryValueKind.DWord);
        }
    }

    private async void CheckLoginServices(object? sender, object args)
    {
        if (Busy.IsActive) return;
        if (manager.Listening)
        {
            loginWait.Stop();
            UpdateDashboard();
            return;
        }
        bool waiting = false;
        await Execute(async () =>
        {
            waiting = Environment.TickCount64 < loginDeadline && manager.AwaitingAutomaticServices()
                && !manager.AutomaticServicesReady();
            if (waiting) return;
            await manager.RefreshServicesAsync();
            if (manager.AwaitingAutomaticServices())
                throw new InvalidOperationException("等待互联服务启动超时，请在「组件」中检查服务状态。");
            await StartLoginShare();
        }, passive: true);
        if (waiting || quitting) return;
        loginWait.Stop();
        UpdateDashboard();
        FinishLogin();
    }

    private void FinishLogin()
    {
        if (manager.Listening) return;
        if (Notice.IsOpen || quickNotice.IsOpen)
            ShowToast(null, "runtime", "互联未能启动", "点击查看原因并检查组件。", 6, ViewComponents);
        else if (!AppWindow.IsVisible && quickWindow == null && !manager.OwnsHost)
            Close();
    }

    private void ViewTasks()
    {
        Reopen([]);
        if (Share.Visibility != Visibility.Visible) Nav.SelectedItem = ShareNav;
        else Scroll.ChangeView(null, 0, null, true);
    }

    private void ShowTrayMainWindow(bool settings = false)
    {
        ShowMainWindow(!settings, closeQuick: quickFiles == null);
        SetForegroundWindow(handle);
        if (settings && !Configuring) ViewAccount(this, new RoutedEventArgs());
    }

    internal void Reopen(string[] arguments, bool refreshHome = true)
    {
        if (arguments is ["--background"]) return;
        if (Configuring)
        {
            if (arguments.Length > 0) setupArguments = arguments;
            Activate();
            return;
        }
        if (localView && arguments.Length > 0)
        {
            Activate();
            Show("当前仅启用本地功能。请在设置中重新配置互联后再使用此入口。");
            return;
        }
        if (arguments is ["--send", .. var paths])
        {
            var selection = new SendSelection(paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
            if (Busy.IsActive) pendingFiles = selection;
            else ShowQuickWindow(selection);
            return;
        }
        if (arguments is ["--control-center"])
        {
            if (quickWindow != null) ActivateQuickWindow();
            else ShowQuickWindow(null);
            return;
        }
        ShowMainWindow(refreshHome, closeQuick: true);
    }

    private void ShowMainWindow(bool refreshHome, bool closeQuick)
    {
        refreshHome = refreshHome && !AppWindow.IsVisible && Home.Visibility == Visibility.Visible && manager.Listening;
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        Activate();
        if (closeQuick) quickWindow?.Close();
        if (refreshHome && !Busy.IsActive) LoadSelectedPage();
    }

    private void ReceiveEvent(string method, Incoming? request, JsonElement? devices, TransferUpdate? update)
    {
        if (!manager.OwnsHost) return;
        if (method == "smartshare.connection.event.deviceListGetResult")
            liveConnections = devices;
        else if (devices.HasValue)
            liveDevices = devices;
        else if (method is "smartshare.midrop.event.deviceAdded" or "smartshare.midrop.event.deviceUpdated"
            or "smartshare.midrop.event.deviceRemoved")
            refreshTargets = true;
        else if (method.StartsWith("smartshare.midrop.event.task", StringComparison.Ordinal)
            || method == "smartshare.midrop.event.updateProgress")
        {
            if (update != null)
            {
                var key = (update.Device, update.TaskId);
                transferFacts.Observe(method, update);
                if (method == "smartshare.midrop.event.taskCreated")
                {
                    removedTransfers.Remove(key);
                    if (update.Receiving == false || update.Receiving == null && update.SourceFile != null)
                        ObserveSend(update.Device, update.TaskId, update.SourceFile);
                }
                UpdateQuickSend(new TransferId(update.Device, update.TaskId, update.Receiving switch
                    { true => 1, false => 0, null => null }, update.Nonce), update.State, update.Error, update.Progress);
                UpdateReceiveNotice(method, update);
                if (update.State is >= 6 and <= 12)
                {
                    if (update.Receiving != true) FinishStagedFile(update.Device, update.TaskId);
                    if (taskDetails.Remove(key, out var finished))
                    {
                        finished.Cancel.IsEnabled = false;
                        UpdateTaskCount();
                    }
                }
                if (method == "smartshare.midrop.event.updateProgress" && taskDetails.TryGetValue(key, out var detail))
                {
                    if (update.Progress is { } progress) detail.Update(progress);
                    return;
                }
                if (update.State is >= 3 and <= 12 && requests.Remove(key))
                    DisplayRequests();
            }
            refreshTasks = true;
            if (request != null)
            {
                var key = (request.DeviceId, request.TaskId);
                removedTransfers.Remove(key);
                if (requests.TryGetValue(key, out var existing) && existing == request) return;
                requests[key] = request;
                DisplayRequests();
                if (Share.Visibility == Visibility.Visible) Scroll.ChangeView(null, 0, null, true);
                ShowReceiveRequest(request);
            }
        }
        else return;
        if (!changes.IsEnabled) changes.Start();
    }

    private async void RefreshChanges(object? sender, object args)
    {
        if (Busy.IsActive) return;
        changes.Stop();
        if (!manager.Listening) return;
        bool targets = refreshTargets, tasks = refreshTasks;
        bool radios = radioChanged;
        radioChanged = false;
        bool reloadCatalog = refreshDeviceCatalog;
        refreshDeviceCatalog = false;
        var devices = liveDevices;
        var connections = liveConnections;
        liveConnections = null;
        var pins = livePins;
        bool requestLevels = refreshBatteries || devices.HasValue || connections.HasValue;
        refreshBatteries = false;
        bool connectionSettings = refreshConnectionSettings;
        refreshConnectionSettings = false;
        bool clipboardSwitch = refreshClipboardSwitch;
        refreshClipboardSwitch = false;
        livePins = null;
        refreshTargets = refreshTasks = false;
        liveDevices = null;
        await Execute(async () =>
        {
            if (clipboardSwitch) await RefreshSettingPages("clipboardSync");
            if (pins.HasValue) ApplyAccountDevices(pins);
            bool cached = false;
            if (reloadCatalog)
            {
                var snapshot = await manager.InvokeAsync("deviceCenter.getDeviceList", new { });
                devices = snapshot.GetProperty("devices");
                cached = snapshot.GetProperty("devicesAreCached").GetBoolean();
            }
            else if (!devices.HasValue && connections is { } list)
                devices = lastDevices.HasValue ? DeviceEntry.MatchConnections(list, lastDevices.Value) : list;
            bool wasEmpty = emptyDeviceList;
            if (devices.HasValue) DisplayDevices(devices.Value, cached);
            else if (pins.HasValue && lastDevices.HasValue) DisplayDevices(lastDevices.Value, lastCached);
            if (tasks) await LoadTasks();
            bool readRadios = !radios || bluetoothOn == null || wifiOn == null;
            if (targets && (quickFiles != null || Share.Visibility == Visibility.Visible)) await LoadTargets(readRadios);
            else if (emptyDeviceList && (!wasEmpty || radios && readRadios)) await ReadRadios();
            if (requestLevels) await RequestBatteries();
            if (connectionSettings) await RefreshSettingPages("connection");
        }, passive: true);
    }

    private bool ConsentGiven => Registry.GetValue(Preferences, "ShareConsent", null) as string == ManagerRuntime.Version;

    private async Task<bool> AllowShare()
    {
        if (ConsentGiven) return true;
        if ((!AppWindow.IsVisible && quickWindow == null) || !await Confirm("开启小米互联",
            "请先在小米电脑管家中阅读并同意官方隐私政策。独立互联会启动小米组件，使用蓝牙、无线网络和设备信息，可能向小米发送诊断数据。\n\n确认已同意，并允许本版本在此电脑上运行？", "确认开启"))
            return false;
        Registry.SetValue(Preferences, "ShareConsent", ManagerRuntime.Version);
        return true;
    }
}
