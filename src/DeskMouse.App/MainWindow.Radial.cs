using DeskMouse.App.DaemonBridge;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeskMouse.App;

public sealed partial class MainWindow
{
    private RadialOverlay? _overlay;
    private List<DaemonRadialMenuItem> _presets = new();
    private List<Microphone> _devices = new();
    private bool _renderingRadial;
    private int _deviceQuery;

    private async Task LoadRadialChoicesAsync()
    {
        var query = ++_deviceQuery;
        try
        {
            if (_presets.Count == 0)
                _presets = (await _cliClient.GetRadialPresetsAsync()).Presets;
            var result = await _cliClient.ListMicrophonesAsync();
            if (query != _deviceQuery || _exiting) return;
            _devices = result.Devices;
            RenderRadial(_uiConfig.RightTriggerHold);
        }
        catch (Exception ex)
        {
            if (_exiting || query != _deviceQuery) return;
            _devices.Clear();
            RenderRadial(_uiConfig.RightTriggerHold);
            RadialNotice.Text = ex.Message;
        }
    }

    private void RenderRadial(DaemonRightTriggerHoldConfig rt)
    {
        _renderingRadial = true;
        try
        {
            RadialSwitch.IsOn = rt.Enabled;
            var menu = rt.RadialMenu;
            string[] directions = { "↑  上", "↗  右上", "→  右", "↘  右下", "↓  下", "↙  左下", "←  左", "↖  左上" };
            int[] cells = { 1, 2, 5, 8, 7, 6, 3, 0 };
            while (RadialSlots.Children.Count > 1)
                RadialSlots.Children.RemoveAt(RadialSlots.Children.Count - 1);
            for (var i = 0; i < 8 && _presets.Count > 0; i++)
            {
                var index = i;
                var item = menu.Items.ElementAtOrDefault(i);
                var choices = new List<DaemonRadialMenuItem>(_presets);
                var current = choices.FindIndex(p => p.Action == (item?.Action ?? "None"));
                if (item != null && (current < 0 || (item.Label.Length > 0 && item.Label != choices[current].Label)))
                {
                    current = choices.Count;
                    choices.Add(item);
                }
                var box = new ComboBox
                {
                    Header = directions[i], HorizontalAlignment = HorizontalAlignment.Stretch,
                    ItemsSource = choices.Select(p => p.Label.Length > 0 ? p.Label : p.Action).ToArray(),
                    SelectedIndex = current
                };
                box.SelectionChanged += async (_, _) =>
                {
                    if (_renderingRadial || box.SelectedIndex < 0 || box.SelectedIndex >= _presets.Count) return;
                    await SaveRadialAsync("radial", "set", index.ToString(), choices[box.SelectedIndex].Id);
                };
                Grid.SetRow(box, cells[i] / 3);
                Grid.SetColumn(box, cells[i] % 3);
                RadialSlots.Children.Add(box);
            }

            MicrophoneChoices.Children.Clear();
            var ids = menu.MicrophoneIds;
            foreach (var id in ids.Concat(_devices.Select(d => d.Id)).Distinct())
            {
                var device = _devices.Find(d => d.Id == id);
                var rank = ids.IndexOf(id);
                var name = device?.Name ?? "离线设备  " + id;
                var check = new CheckBox
                {
                    IsChecked = rank >= 0,
                    Content = (rank < 0 ? "" : $"{rank + 1}   ") + name + (device?.IsDefault == true ? "   ·   当前默认" : "")
                };
                ToolTipService.SetToolTip(check, id);
                check.Click += async (_, _) =>
                {
                    var next = new List<string>(ids);
                    if (check.IsChecked == true) next.Add(id);
                    else next.Remove(id);
                    await SaveRadialAsync(new[] { "mic", "select" }.Concat(next).ToArray());
                };
                MicrophoneChoices.Children.Add(check);
            }
            var online = _devices.Count(d => ids.Contains(d.Id));
            CycleButton.IsEnabled = _devices.Any(d => ids.Contains(d.Id) && !d.IsDefault);
            RadialNotice.Text = ids.Count < 2 ? "勾选两个或更多麦克风，即可来回切换。"
                : $"已选择 {ids.Count} 个输入设备，{online} 个在线。";
        }
        finally { _renderingRadial = false; }
    }

    private async Task SaveRadialAsync(params string[] args)
    {
        RadialCard.IsHitTestVisible = false;
        await _configOpLock.WaitAsync();
        try
        {
            if (_exiting || await AbortIfExternalConfigChangedLockedAsync()) return;
            _uiConfig = await _cliClient.EditRadialAsync(args);
            _configSignature = TryGetConfigSignature();
            RenderRadial(_uiConfig.RightTriggerHold);
        }
        catch (Exception ex)
        {
            RenderRadial(_uiConfig.RightTriggerHold);
            RadialNotice.Text = "保存失败：" + ex.Message;
        }
        finally
        {
            _configOpLock.Release();
            RadialCard.IsHitTestVisible = true;
        }
    }

    private async void RadialSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (!_renderingRadial && !_suppressConfigEvents)
            await SaveRadialAsync("radial", RadialSwitch.IsOn ? "on" : "off");
    }

    private void RefreshMicrophones_Click(object sender, RoutedEventArgs e) => _ = LoadRadialChoicesAsync();

    private async void CycleMicrophone_Click(object sender, RoutedEventArgs e)
    {
        CycleButton.IsEnabled = false;
        try { OnMicrophoneReceived(true, (await _cliClient.CycleMicrophoneAsync()).Device.Name); }
        catch (Exception ex) { OnMicrophoneReceived(false, ex.Message); }
    }

    private void OnMicrophoneReceived(bool ok, string message) => _dispatcherQueue.TryEnqueue(() =>
    {
        if (_exiting) return;
        AppendLog((ok ? "当前麦克风：" : "切换失败：") + message);
        _ = LoadRadialChoicesAsync();
        try { (_overlay ??= new RadialOverlay()).Notify(ok, message); }
        catch (Exception ex) { AppendLog("麦克风提示失败：" + ex.Message); }
    });

    private void OnKeyboardModeReceived(bool dualPad, string message) => _dispatcherQueue.TryEnqueue(() =>
    {
        if (_exiting) return;
        _uiConfig.KeyboardDualPad = dualPad;
        AppendLog("软键盘右板模式：" + message);
        try { (_overlay ??= new RadialOverlay()).Notify(true, message, "软键盘右板模式"); }
        catch (Exception ex) { AppendLog("键盘模式提示失败：" + ex.Message); }
    });

    private void PreviewRadial_Click(object sender, RoutedEventArgs e)
    {
        try { (_overlay ??= new RadialOverlay()).Preview(_uiConfig.RightTriggerHold.RadialMenu); }
        catch (Exception ex) { RadialNotice.Text = "预览失败：" + ex.Message; }
    }
}
