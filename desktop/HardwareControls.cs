using HyperFluent.Hardware;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using System.Text.Json;
using Windows.Storage.Pickers;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private IHardwarePlugin[] hardware = [];
    private readonly HardwarePluginCatalog pluginCatalog;
    private readonly StackPanel quickHardware = new() { Spacing = 8 };
    private XiaomiFnKWatcher? fnKWatcher;
    private long fnKNextAllowed;
    private int fnKBusy;

    private void UpdateFnKWatcher()
    {
        if (Configuring || localView || !manager.Ready || manager.UseOfficialHost || XiaomiModes.DetectModel() == null)
        {
            StopFnKWatcher();
            return;
        }
        if (fnKWatcher != null) return;
        fnKWatcher = XiaomiFnKWatcher.TryStart(OnXiaomiFnKPressed, OnXiaomiModeChanged);
    }

    private void StopFnKWatcher()
    {
        fnKWatcher?.Dispose();
        fnKWatcher = null;
    }

    private void OnXiaomiFnKPressed()
    {
        if (XiaomiModes.HasOfficialClientProcess()) return;
        long now = Environment.TickCount64;
        if (now < Volatile.Read(ref fnKNextAllowed)) return;
        if (Interlocked.CompareExchange(ref fnKBusy, 1, 0) != 0) return;
        Volatile.Write(ref fnKNextAllowed, now + 350);
        if (!DispatcherQueue.TryEnqueue(() => _ = HandleXiaomiFnKAsync()))
            Volatile.Write(ref fnKBusy, 0);
    }

    private void OnXiaomiModeChanged()
    {
        if (Volatile.Read(ref fnKBusy) != 0) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (HardwareRows.Visibility == Visibility.Visible || quickWindow != null && quickFiles == null)
                _ = LoadHardware();
        });
    }

    private async Task HandleXiaomiFnKAsync()
    {
        try
        {
            if (Configuring || localView || !manager.Ready || manager.UseOfficialHost) return;
            if (hardware.OfType<XiaomiModes>().FirstOrDefault() is not { } xiaomi) return;
            if (await xiaomi.CycleAsync() is { } next)
            {
                UpdateShareMode(next);
                if (HardwareRows.Visibility == Visibility.Visible || quickWindow != null && quickFiles == null)
                    await LoadHardware();
            }
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or InvalidDataException
            or Thrift.TException or OperationCanceledException or JsonException or KeyNotFoundException
            or FormatException or OverflowException or TimeoutException)
        {
            Show($"Fn+K 切换性能档位失败：{error.Message}", InfoBarSeverity.Warning);
        }
        finally
        {
            Volatile.Write(ref fnKBusy, 0);
        }
    }

    private async Task<List<(IHardwarePlugin Plugin, HardwareState? State, string? Error)>> ReadHardware(IHardwarePlugin? changed = null)
    {
        var states = new List<(IHardwarePlugin Plugin, HardwareState? State, string? Error)>();
        foreach (var plugin in hardware)
        {
            if ((Configuring || localView) && plugin is XiaomiModes) continue;
            if (!Configuring && !plugin.ShowInOverview && HardwareRows.Visibility != Visibility.Visible && quickPage == "home" && plugin != changed)
                continue;
            try
            {
                if (await plugin.ReadAsync() is { } state) states.Add((plugin, state, null));
            }
            catch (Exception error) when (error is InvalidOperationException or IOException or InvalidDataException
                or System.ComponentModel.Win32Exception or System.Management.ManagementException or UnauthorizedAccessException
                or Thrift.TException or OperationCanceledException or System.Text.Json.JsonException or KeyNotFoundException
                or FormatException or OverflowException or TimeoutException)
            {
                states.Add((plugin, null, error.Message));
            }
        }
        return states;
    }

    private async Task LoadHardware(IHardwarePlugin? changed = null, int? requested = null)
    {
        var states = await ReadHardware(changed);
        if (states.FirstOrDefault(item => item.Plugin is XiaomiModes).State is { } xiaomi)
            UpdateShareMode(xiaomi.Current);
        void Populate(StackPanel panel, bool overview)
        {
            panel.Children.Clear();
            if (!overview) panel.Children.Add(HardwarePluginManager());
            foreach (var (plugin, state, error) in states)
            {
                if (overview && (!plugin.ShowInOverview || state?.Choices.Count > 5)) continue;
                var card = new Grid { Style = (Style)Root.Resources["Panel"], Padding = new Thickness(12, 8, 12, 12) };
                var body = new StackPanel { Spacing = 6 };
                card.Children.Add(body);
                var title = plugin.Name + (state == null ? " · 不可用" : $"  ·  {state.Label}");
                if (overview) body.Children.Add(QuickLink(title, Art.Icon("hardware", 22), () => OpenQuickPage("hardware")));
                else
                {
                    body.Children.Add(new TextBlock { Text = title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                    body.Children.Add(new TextBlock { Text = plugin.Provider, Style = (Style)Root.Resources["Detail"] });
                }
                if (state != null) body.Children.Add(HardwareSelector(plugin, state));
                else body.Children.Add(new TextBlock { Text = error, TextWrapping = TextWrapping.Wrap });
                panel.Children.Add(card);
            }
            if (panel.Children.Count == 0)
                panel.Children.Add(overview ? QuickLink("性能与硬件", Art.Icon("hardware", 22), () => OpenQuickPage("hardware"))
                    : new TextBlock { Text = "未检测到适用的硬件插件。" });
        }
        if (HardwareRows.Visibility == Visibility.Visible) Populate(HardwareRows, false);
        if (quickWindow != null && quickFiles == null) Populate(quickHardware, quickPage == "home");
        if (changed != null && states.FirstOrDefault(item => item.Plugin == changed).State?.Current != requested)
            Show($"{changed.Name}未切换到所选值，请检查供电和厂商服务。", InfoBarSeverity.Warning);
    }

    private StackPanel HardwarePluginManager()
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = "机型插件", FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        panel.Children.Add(new TextBlock
        {
            Text = "可从 GitHub 下载插件 ZIP，或导入本地开发版本。启停和新插件会在下次启动 HyperFluent 后生效。",
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Root.Resources["Detail"]
        });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var import = new Button { Content = "导入插件" };
        import.Click += async (_, _) => await ImportHardwarePlugin();
        var folder = new Button { Content = "打开插件目录" };
        folder.Click += (_, _) => OpenHardwarePluginDirectory();
        actions.Children.Add(import);
        actions.Children.Add(folder);
        panel.Children.Add(actions);
        foreach (var record in pluginCatalog.Records)
        {
            var toggle = new ToggleSwitch { Header = $"{record.Manifest.Name} · {record.Manifest.Version}", IsOn = record.Enabled };
            toggle.Toggled += (_, _) =>
            {
                pluginCatalog.SetEnabled(record, toggle.IsOn);
                Show("插件状态将在下次启动时生效。", InfoBarSeverity.Informational);
            };
            var description = record.Error ?? record.Manifest.Description;
            panel.Children.Add(new StackPanel
            {
                Spacing = 2,
                Children = { toggle, new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap, Style = (Style)Root.Resources["Detail"] } }
            });
        }
        return panel;
    }

    private async Task ImportHardwarePlugin()
    {
        var picker = new FileOpenPicker { FileTypeFilter = { ".zip", ".dll" } };
        WinRT.Interop.InitializeWithWindow.Initialize(picker, handle);
        var file = await picker.PickSingleFileAsync();
        if (file == null) return;
        try
        {
            pluginCatalog.Import(file.Path);
            Show("插件已导入。重启 HyperFluent 后会加载它。", InfoBarSeverity.Success);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or InvalidOperationException or JsonException)
        {
            Show($"插件导入失败：{error.Message}", InfoBarSeverity.Error);
        }
    }

    private static void OpenHardwarePluginDirectory()
    {
        Directory.CreateDirectory(HardwarePluginCatalog.UserDirectory);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = HardwarePluginCatalog.UserDirectory,
            UseShellExecute = true
        });
    }

    private Grid HardwareSelector(IHardwarePlugin plugin, HardwareState state)
    {
        var grid = new Grid { ColumnSpacing = 6 };
        async void Apply(int value) => await Execute(async () =>
        {
            try
            {
                await plugin.SetAsync(value);
            }
            finally
            {
                await LoadHardware(plugin, value);
            }
        });
        if (state.Choices.Count > 5)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var slider = new Slider { Maximum = state.Choices.Count - 1, StepFrequency = 1, IsThumbToolTipEnabled = false,
                Value = state.Choices.ToList().FindIndex(option => option.Value == state.Current) };
            AutomationProperties.SetName(slider, plugin.Name);
            var save = new Button { Content = $"应用 {state.Label}", IsEnabled = false, MinWidth = 96 };
            slider.ValueChanged += (_, args) =>
            {
                var choice = state.Choices[(int)args.NewValue];
                save.Content = $"应用 {choice.Label}";
                save.IsEnabled = choice.Value != state.Current;
            };
            save.Click += (_, _) => Apply(state.Choices[(int)slider.Value].Value);
            Grid.SetColumn(save, 1);
            grid.Children.Add(slider);
            grid.Children.Add(save);
        }
        else foreach (var choice in state.Choices)
        {
            var button = new Button { Content = choice.Label, HorizontalAlignment = HorizontalAlignment.Stretch };
            if (choice.Value == state.Current)
                button.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
            button.Click += (_, _) => Apply(choice.Value);
            Grid.SetColumn(button, grid.ColumnDefinitions.Count);
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.Children.Add(button);
        }
        return grid;
    }
}
