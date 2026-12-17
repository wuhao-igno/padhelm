using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using DeskMouse.Core.Coexistence;
using DeskMouse.Core.Companion;
using DeskMouse.Core.Config;
using DeskMouse.Core.Input;
using DeskMouse.Core.Input.Vhf;
using DeskMouse.Core.Runtime;
using DeskMouse.SteamSync;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.UI;

namespace DeskMouse.App;

/// <summary>
/// WinUI 3 主窗口：Fluent 卡片式状态 / 参数 / 键位 / Steam 同步 / 实时日志界面，
/// 并在关闭时隐藏到系统托盘。所有界面状态只在 UI 线程读写。
/// </summary>
public sealed partial class MainWindow : Window
{
    private const int MaxLogEntries = 30;
    private const int SwRestore = 9;
    private const string SteamSyncPreviewHint = "预览完成，尚未写入。确认后将写入上方路径。";

    private static readonly (string Input, ControllerButton Button)[] SteamSyncSlots =
    {
        ("R1", ControllerButton.RightShoulder),
        ("L1", ControllerButton.LeftShoulder),
        ("A", ControllerButton.South),
        ("B", ControllerButton.East),
        ("X", ControllerButton.West),
        ("Y", ControllerButton.North),
        ("DPadUp", ControllerButton.DPadUp),
        ("DPadDown", ControllerButton.DPadDown),
        ("DPadLeft", ControllerButton.DPadLeft),
        ("DPadRight", ControllerButton.DPadRight),
    };

    private static readonly BindingOption[] BindingOptionList =
    {
        new("鼠标左键", ActionBinding.Mouse(MouseButtonKind.Left)),
        new("鼠标右键", ActionBinding.Mouse(MouseButtonKind.Right)),
        new("鼠标中键", ActionBinding.Mouse(MouseButtonKind.Middle)),
        new("Enter", ActionBinding.Key(VirtualKeyCode.Return)),
        new("Esc", ActionBinding.Key(VirtualKeyCode.Escape)),
        new("右 Ctrl", ActionBinding.Key(VirtualKeyCode.RightControl)),
        new("方向键 上", ActionBinding.Key(VirtualKeyCode.Up)),
        new("方向键 下", ActionBinding.Key(VirtualKeyCode.Down)),
        new("方向键 左", ActionBinding.Key(VirtualKeyCode.Left)),
        new("方向键 右", ActionBinding.Key(VirtualKeyCode.Right)),
        new("Backspace（删除）", ActionBinding.Key(VirtualKeyCode.Backspace)),
        new("Space（空格）", ActionBinding.Key(VirtualKeyCode.Space)),
        new("Tab", ActionBinding.Key(VirtualKeyCode.Tab)),
        new("音量+", ActionBinding.Key(VirtualKeyCode.VolumeUp)),
        new("音量-", ActionBinding.Key(VirtualKeyCode.VolumeDown)),
        new("播放暂停", ActionBinding.Key(VirtualKeyCode.MediaPlayPause)),
        new("切换触摸键盘（SystemAction: ToggleTouchKeyboard）", ActionBinding.System(SystemActionType.ToggleTouchKeyboard)),
        new("未绑定", ActionBinding.None),
    };

    private readonly DispatcherQueue _dispatcherQueue;
    private readonly ConfigStore _configStore;
    private readonly Sdl3ControllerBackend _backend;
    private readonly CompositeInputInjector _injector;
    private readonly DeskMouseEngine _engine;
    private readonly bool _isAdministrator;
    private readonly ObservableCollection<LogItem> _logItems = new();
    private readonly DispatcherTimer _saveTimer;
    private readonly DispatcherTimer _configPollTimer;
    private readonly AudioHapticsManager _audioHapticsManager = new();

    private SlotEditor[] _slots = Array.Empty<SlotEditor>();
    private SlotEditor[] _leftLayerSlots = Array.Empty<SlotEditor>();
    private TrayIconManager? _tray;
    private AppConfig _uiConfig = DefaultConfig.Create();
    private string? _configSignature;
    private RuntimeStatus? _latestStatus;
    private AudioHapticsStatus? _latestAudioHapticsStatus;

    private RuntimeState? _lastLoggedState;
    private string _lastLoggedMessage = string.Empty;
    private string _lastLoggedController = string.Empty;
    private InputBackendKind? _lastLoggedBackend;
    private string? _lastLoggedFallbackReason;

    // 构造期间（InitializeComponent 会触发若干控件事件）先屏蔽事件，界面初始化完再放开。
    private bool _suppressConfigEvents = true;
    private bool _sliderChangePending;
    private bool _exiting;
    private bool _coreCleanedUp;
    private bool _allCleanedUp;
    private bool _syncBusy;
    private bool _autoStartOperationInProgress;
    private SteamTemplateMode _pendingSyncMode = SteamTemplateMode.Mapped;
    private bool? _steamLayoutIsBlank;
    private bool _blankLayoutCheckRunning;
    private bool _blankLayoutCheckQueued;
    private bool _audioHapticsBusy;
    private bool _audioHapticsRefreshRunning;

    public MainWindow()
    {
        InitializeComponent();

        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
        _isAdministrator = CheckIsAdministrator();
        _configStore = new ConfigStore();
        _backend = new Sdl3ControllerBackend(AppContext.BaseDirectory);
        _injector = new CompositeInputInjector();
        _engine = new DeskMouseEngine(
            _configStore,
            _backend,
            _injector,
            new SteamWatcher(),
            new RuntimeStatusStore());
        _engine.StatusChanged += OnEngineStatusChanged;

        InitializeWindowChrome();

        LogList.ItemsSource = _logItems;
        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(380) };
        _saveTimer.Tick += SaveDebounceTimer_Tick;
        _configPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _configPollTimer.Tick += ConfigPollTimer_Tick;

        InitializeSlotEditors();

        ConfigLoadResult loadResult;
        try
        {
            loadResult = _configStore.LoadWithResult();
        }
        catch (Exception ex)
        {
            // 极端情况下（例如目录无写权限）也尽量把界面显示出来并说明原因。
            loadResult = new ConfigLoadResult(DefaultConfig.Create(), loadedFromDisk: false, error: ex.Message);
        }

        _uiConfig = loadResult.Config.Clone();
        _configSignature = TryGetConfigSignature();
        ApplyConfigToUi(_uiConfig);

        // 计划任务状态查询完成前，开关先显示配置中的意图值（此时被禁用）。
        AutoStartSwitch.IsOn = _uiConfig.AutoStart;
        PermissionText.Text = _isAdministrator ? "管理员（可穿透 UIPI）" : "标准用户（可能受 UIPI 拦截）";
        ConfigPathText.Text = _configStore.ConfigPath;
        VersionText.Text = "WinUI 3 · v" + GetAppVersion();

        _suppressConfigEvents = false;

        AppendLog("应用已启动。");
        AppendLog("配置已加载：" + _uiConfig.CountEffectiveBindings() + " 个有效绑定；" + _configStore.ConfigPath);
        if (loadResult.RecoveredFromCorruptFile)
        {
            AppendLog("配置文件损坏，已备份并回退默认配置：" + (loadResult.BackupPath ?? "（未知备份路径）"));
            ShowNotice(InfoBarSeverity.Warning, "配置文件已回退默认值",
                "原配置无法解析，已备份到：" + (loadResult.BackupPath ?? "（未知）"));
        }
        else if (loadResult.CreatedDefaultFile)
        {
            AppendLog("首次启动：已写出默认配置 config.json。");
        }
        else if (loadResult.MigratedFromV1)
        {
            AppendLog("旧版 schemaVersion 1 配置已无损迁移为 v3：补齐右触摸板按压、View 与默认 LT 组合键（LT+B=删除、LT+A=空格）。");
        }
        else if (loadResult.MigratedFromV2)
        {
            AppendLog("旧版 schemaVersion 2 配置已无损迁移为 v3：已应用/保留 LT 组合键层配置。");
        }
        else if (!string.IsNullOrEmpty(loadResult.Error))
        {
            AppendLog("加载配置异常：" + loadResult.Error);
        }

        try
        {
            _engine.Start();
            AppendLog("引擎已启动（PID " + Environment.ProcessId + "）。");
            var snapshot = _engine.Snapshot;
            _latestStatus = snapshot;
            ApplyStatusUi(snapshot);
            LogStatusTransition(snapshot);
        }
        catch (Exception ex)
        {
            AppendLog("引擎启动失败：" + ex.Message);
            ShowNotice(InfoBarSeverity.Error, "引擎启动失败", ex.Message);
            var failed = new RuntimeStatus
            {
                Pid = Environment.ProcessId,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
                State = RuntimeState.Error,
                SteamState = SteamState.NoSteam,
                ControllerName = string.Empty,
                ForegroundElevated = false,
                ConfigPath = _configStore.ConfigPath,
                BindingsCount = _uiConfig.CountEffectiveBindings(),
                InputBackend = _injector.BackendKind,
                InputBackendName = _injector.BackendName,
                VirtualHidReady = _injector.VirtualHidReady,
                VirtualHidVersion = _injector.VirtualHidVersion,
                FallbackReason = _injector.FallbackReason,
                LastMessage = "引擎启动失败：" + ex.Message,
            };
            _latestStatus = failed;
            ApplyStatusUi(failed);
            LogStatusTransition(failed);
        }

        // 纯 Win32 托盘图标与窗口消息钩子（Power / 会话结束 / 单实例唤起 / 托盘菜单）。
        try
        {
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "DeskMouse.ico");
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            _tray = new TrayIconManager(
                hwnd,
                iconPath,
                showRequested: () => _dispatcherQueue.TryEnqueue(ShowMainWindow),
                togglePauseRequested: () => _dispatcherQueue.TryEnqueue(TogglePause),
                toggleNaturalScrollRequested: () => _dispatcherQueue.TryEnqueue(ToggleNaturalScrollFromTray),
                toggleTrackpadHapticsRequested: () => _dispatcherQueue.TryEnqueue(ToggleTrackpadHapticsFromTray),
                syncRequested: () => _dispatcherQueue.TryEnqueue(() => _ = SyncFromTrayAsync()),
                exitRequested: () => _dispatcherQueue.TryEnqueue(RequestExit),
                isPaused: () => _engine.IsPaused,
                isNaturalScrollEnabled: () => _uiConfig.InvertVerticalScroll,
                isTrackpadHapticsEnabled: () => _uiConfig.TrackpadHapticsEnabled,
                toggleAudioHapticsRequested: () => _dispatcherQueue.TryEnqueue(() => _ = ToggleAudioHapticsFromTrayAsync()),
                isAudioHapticsRunning: IsAudioHapticsRunningForTray,
                powerSuspend: _engine.NotifyPowerSuspend,
                powerResume: _engine.NotifyPowerResume,
                systemShutdownRequested: HandleSystemShutdown,
                log: message => _dispatcherQueue.TryEnqueue(() => AppendLog("托盘：" + message)));
        }
        catch (Exception ex)
        {
            AppendLog("系统托盘初始化失败：" + ex.Message);
            Program.WriteEarlyLog("系统托盘初始化失败：" + ex);
        }

        if (_tray is not null)
        {
            Program.WriteEarlyLog(_tray.IsIconAdded ? "系统托盘图标已添加。" : "系统托盘图标添加失败（详见界面日志）。");
        }

        if (_latestStatus is not null)
        {
            _tray?.SetTooltip(BuildTrayTooltip(_latestStatus.State));
        }

        AppWindow.Closing += AppWindow_Closing;
        Closed += MainWindow_Closed;

        _configPollTimer.Start();
        UpdatePauseButtonText();

        if (Program.StartMinimized)
        {
            AppendLog("以 --minimized 启动：主窗口保持隐藏，仅驻留系统托盘。");
        }

        _ = InitializeAutoStartStateAsync();
        _ = RefreshBlankLayoutHintAsync();
        _ = RefreshAudioHapticsStatusAsync();
    }

    // ------------------------------------------------------------------
    // 窗口与托盘
    // ------------------------------------------------------------------

    private void InitializeWindowChrome()
    {
        try
        {
            ApplyInitialWindowBounds();
        }
        catch
        {
            // 窗口尺寸 / 位置设置失败不影响功能。
        }

        try
        {
            var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "DeskMouse.ico");
            if (File.Exists(icon))
            {
                AppWindow.SetIcon(icon);
            }
        }
        catch
        {
            // 图标装饰失败不影响功能。
        }

        try
        {
            // Windows 11 的云母背景；不支持的旧系统或远程桌面会进入 catch。
            SystemBackdrop = new MicaBackdrop();
        }
        catch
        {
            // 忽略。
        }
    }

    private void ApplyInitialWindowBounds()
    {
        // 以 DIP 为单位取 920×720，再按当前屏幕 DPI 换算成物理像素，限制在工作区 92% 内。
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var dpi = GetDpiForWindow(hwnd);
        var scale = dpi > 0 ? dpi / 96.0 : 1.0;
        var workArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;

        var maxWidth = (int)Math.Round(workArea.Width * 0.92);
        var maxHeight = (int)Math.Round(workArea.Height * 0.92);
        var width = Math.Min((int)Math.Round(920 * scale), maxWidth);
        var height = Math.Min((int)Math.Round(720 * scale), maxHeight);
        width = Math.Max(width, Math.Min((int)Math.Round(800 * scale), maxWidth));
        height = Math.Max(height, Math.Min((int)Math.Round(600 * scale), maxHeight));

        var x = workArea.X + (workArea.Width - width) / 2;
        var y = workArea.Y + (workArea.Height - height) / 2;
        AppWindow.MoveAndResize(new RectInt32(x, y, width, height));
    }

    /// <summary>显示、还原并激活主窗口（托盘点击、单实例唤起、首次正常启动都走这里）。</summary>
    public void ShowMainWindow()
    {
        if (_exiting)
        {
            return;
        }

        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            if (IsIconic(hwnd))
            {
                ShowWindow(hwnd, SwRestore);
            }

            AppWindow.Show();
            Activate();
            SetForegroundWindow(hwnd);
        }
        catch (Exception ex)
        {
            Program.WriteEarlyLog("显示主窗口失败：" + ex.Message);
        }
    }

    private void HideToTray()
    {
        if (_exiting)
        {
            return;
        }

        if (_tray is null || !_tray.IsIconAdded)
        {
            AppendLog("系统托盘图标不可用，无法隐藏主窗口。");
            return;
        }

        try
        {
            AppWindow.Hide();
            AppendLog("主窗口已隐藏到系统托盘；双击托盘图标可重新显示。");
        }
        catch (Exception ex)
        {
            AppendLog("隐藏主窗口失败：" + ex.Message);
        }
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        HideToTray();
    }

    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_exiting)
        {
            return;
        }

        // 系统会话正在结束（WM_QUERYENDSESSION 之后），不拦截关闭。
        if (_tray?.IsSessionEnding == true)
        {
            _exiting = true;
            CleanupAll();
            return;
        }

        if (_tray is null || !_tray.IsIconAdded)
        {
            // 没有托盘图标时若还拦截关闭，窗口就再也找不回来了；此时允许关闭并释放资源。
            _exiting = true;
            AppendLog("系统托盘不可用，关闭主窗口时直接退出并释放输入。");
            CleanupAll();
            return;
        }

        // 点击右上角 X / Alt+F4：隐藏到托盘，不退出。
        args.Cancel = true;
        HideToTray();
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        _exiting = true;
        CleanupAll();
    }

    /// <summary>托盘菜单「退出程序」：真正退出并释放全部按键与手柄句柄。</summary>
    private void RequestExit()
    {
        if (_exiting)
        {
            return;
        }

        _exiting = true;
        try
        {
            AppendLog("正在退出程序：释放全部按键与手柄…");
        }
        catch
        {
            // 忽略日志异常。
        }

        CleanupAll();

        try
        {
            Close();
        }
        catch
        {
            // 已关闭时忽略。
        }

        try
        {
            Application.Current?.Exit();
        }
        catch
        {
            // 退出路径尽力而为。
        }
    }

    /// <summary>WM_ENDSESSION：在系统关机 / 注销时同步释放全部输入与手柄句柄。</summary>
    private void HandleSystemShutdown()
    {
        if (_exiting)
        {
            return;
        }

        _exiting = true;
        try
        {
            AppendLog("系统即将关机：立即释放全部按键与手柄。");
        }
        catch
        {
            // 忽略日志异常。
        }

        // 关键清理必须同步完成：先停引擎（内部会 ResetAndRelease 全部按键并关闭手柄）。
        CleanupCore();

        // 托盘子类与窗口退出放到下一轮消息里做，避免在窗口子类化回调里移除自己。
        _dispatcherQueue.TryEnqueue(() =>
        {
            CleanupAll();
            try
            {
                Application.Current?.Exit();
            }
            catch
            {
                // 系统关机时忽略。
            }
        });
    }

    private void CleanupCore()
    {
        if (_coreCleanedUp)
        {
            return;
        }

        _coreCleanedUp = true;

        try
        {
            _saveTimer.Stop();
        }
        catch
        {
            // 忽略。
        }

        try
        {
            _configPollTimer.Stop();
        }
        catch
        {
            // 忽略。
        }

        try
        {
            _engine.StatusChanged -= OnEngineStatusChanged;
        }
        catch
        {
            // 忽略。
        }

        try
        {
            // Dispose 内部 Stop 工作线程；工作线程 finally 会释放全部按键、手柄并删除状态文件。
            _engine.Dispose();
        }
        catch (Exception ex)
        {
            Program.WriteEarlyLog("停止引擎失败：" + ex.Message);
        }

        try
        {
            _backend.Dispose();
        }
        catch
        {
            // 退出阶段尽力而为。
        }

        try
        {
            _injector.Dispose();
        }
        catch
        {
            // 退出阶段尽力而为。
        }
    }

    private void CleanupAll()
    {
        if (_allCleanedUp)
        {
            return;
        }

        _allCleanedUp = true;
        CleanupCore();

        try
        {
            _tray?.Dispose();
        }
        catch
        {
            // 忽略。
        }

        _tray = null;
    }

    // ------------------------------------------------------------------
    // 配置与界面（热重载双向感知）
    // ------------------------------------------------------------------

    private void InitializeSlotEditors()
    {
        _slots = new[]
        {
            new SlotEditor(R1Combo, ControllerButton.RightShoulder, "R1 右肩键"),
            new SlotEditor(L1Combo, ControllerButton.LeftShoulder, "L1 左肩键"),
            new SlotEditor(ACombo, ControllerButton.South, "A 确认"),
            new SlotEditor(BCombo, ControllerButton.East, "B 返回"),
            new SlotEditor(XCombo, ControllerButton.West, "X 语音唤醒"),
            new SlotEditor(YCombo, ControllerButton.North, "Y 鼠标中键"),
            new SlotEditor(DPadUpCombo, ControllerButton.DPadUp, "十字键 上"),
            new SlotEditor(DPadDownCombo, ControllerButton.DPadDown, "十字键 下"),
            new SlotEditor(DPadLeftCombo, ControllerButton.DPadLeft, "十字键 左"),
            new SlotEditor(DPadRightCombo, ControllerButton.DPadRight, "十字键 右"),
            new SlotEditor(L4Combo, ControllerButton.L4, "L4 左背键上"),
            new SlotEditor(L5Combo, ControllerButton.L5, "L5 左背键下"),
            new SlotEditor(R4Combo, ControllerButton.R4, "R4 右背键上"),
            new SlotEditor(R5Combo, ControllerButton.R5, "R5 右背键下"),
            new SlotEditor(RightTrackpadClickCombo, ControllerButton.RightTrackpadClick, "右触控板按压"),
            new SlotEditor(LeftTrackpadClickCombo, ControllerButton.LeftTrackpadClick, "左触控板按压"),
        };

        _leftLayerSlots = new[]
        {
            new SlotEditor(LtACombo, ControllerButton.South, "LT + A"),
            new SlotEditor(LtBCombo, ControllerButton.East, "LT + B"),
            new SlotEditor(LtXCombo, ControllerButton.West, "LT + X"),
            new SlotEditor(LtYCombo, ControllerButton.North, "LT + Y"),
            new SlotEditor(LtDPadUpCombo, ControllerButton.DPadUp, "LT + 十字键 上"),
            new SlotEditor(LtDPadDownCombo, ControllerButton.DPadDown, "LT + 十字键 下"),
            new SlotEditor(LtDPadLeftCombo, ControllerButton.DPadLeft, "LT + 十字键 左"),
            new SlotEditor(LtDPadRightCombo, ControllerButton.DPadRight, "LT + 十字键 右"),
        };

        InitializeComboOptions(_slots);
        InitializeComboOptions(_leftLayerSlots);
    }

    private static void InitializeComboOptions(IEnumerable<SlotEditor> slots)
    {
        foreach (var slot in slots)
        {
            slot.Combo.Items.Clear();
            foreach (var option in BindingOptionList)
            {
                slot.Combo.Items.Add(new ComboBoxItem { Content = option.Label, Tag = option.Binding });
            }
        }
    }

    private static void PopulateBindingCombo(SlotEditor slot, ActionBinding current)
    {
        var combo = slot.Combo;
        combo.Items.Clear();
        var selectedIndex = -1;
        for (var i = 0; i < BindingOptionList.Length; i++)
        {
            var option = BindingOptionList[i];
            combo.Items.Add(new ComboBoxItem { Content = option.Label, Tag = option.Binding });
            if (option.Binding == current)
            {
                selectedIndex = i;
            }
        }

        if (selectedIndex < 0)
        {
            // 外部 Agent 写入的内置列表之外的合法动作也要如实显示，绝不强行改成默认值。
            combo.Items.Add(new ComboBoxItem { Content = "自定义：" + current, Tag = current });
            selectedIndex = combo.Items.Count - 1;
        }

        combo.SelectedIndex = selectedIndex;
    }

    private static ActionBinding GetBindingFromMap(
        IReadOnlyDictionary<string, ActionBinding>? bindings,
        ControllerButton button)
    {
        if (bindings is null)
        {
            return ActionBinding.None;
        }

        foreach (var pair in bindings)
        {
            if (ControllerButtonCatalog.TryParseName(pair.Key, out var candidate) && candidate == button)
            {
                return pair.Value;
            }
        }

        return ActionBinding.None;
    }

    private static Dictionary<string, ActionBinding> WithUpdatedBinding(
        IReadOnlyDictionary<string, ActionBinding>? bindings,
        ControllerButton button,
        ActionBinding binding)
    {
        var next = new Dictionary<string, ActionBinding>(StringComparer.Ordinal);
        if (bindings is not null)
        {
            foreach (var pair in bindings)
            {
                if (ControllerButtonCatalog.TryParseName(pair.Key, out var candidate) && candidate == button)
                {
                    // 兼容 R1 / RightShoulder 等别名：同一手柄按键只保留一条规范键名的绑定。
                    continue;
                }

                next[pair.Key] = pair.Value;
            }
        }

        if (!binding.IsNone)
        {
            next[ControllerButtonCatalog.GetCanonicalName(button)] = binding;
        }

        return next;
    }

    private static string FormatBindingLabel(ActionBinding binding)
    {
        foreach (var option in BindingOptionList)
        {
            if (option.Binding == binding)
            {
                return option.Label;
            }
        }

        return binding.IsNone ? "未绑定" : binding.ToString();
    }

    private static SlotEditor? FindSlotByCombo(IEnumerable<SlotEditor> slots, ComboBox combo)
    {
        foreach (var slot in slots)
        {
            if (ReferenceEquals(slot.Combo, combo))
            {
                return slot;
            }
        }

        return null;
    }

    private void ApplyConfigToUi(AppConfig config)
    {
        // 保留之前的屏蔽状态：构造期间（初始为 true）调用后仍然保持屏蔽，直到所有控件初始化完毕。
        var previousSuppress = _suppressConfigEvents;
        _suppressConfigEvents = true;
        try
        {
            _sliderChangePending = false;

            MouseSensitivitySlider.Value = Math.Clamp(
                config.MouseSensitivity, MouseSensitivitySlider.Minimum, MouseSensitivitySlider.Maximum);
            MouseSensitivityValueText.Text = FormatNumber(config.MouseSensitivity);

            ScrollSensitivitySlider.Value = Math.Clamp(
                config.ScrollSensitivity, ScrollSensitivitySlider.Minimum, ScrollSensitivitySlider.Maximum);
            ScrollSensitivityValueText.Text = FormatNumber(config.ScrollSensitivity);

            InvertVerticalCheckBox.IsChecked = config.InvertVerticalScroll;
            InvertHorizontalCheckBox.IsChecked = config.InvertHorizontalScroll;

            TrackpadHapticsSwitch.IsOn = config.TrackpadHapticsEnabled;
            TrackpadHapticsStrengthCombo.SelectedIndex = config.TrackpadHapticsStrength switch
            {
                TrackpadHapticStrength.Low => 0,
                TrackpadHapticStrength.High => 2,
                _ => 1,
            };
            TrackpadHapticsStrengthCombo.IsEnabled = config.TrackpadHapticsEnabled;

            SteamModeCombo.SelectedIndex = config.SteamCoexistenceMode switch
            {
                SteamCoexistenceMode.OffOnlyInGame => 1,
                SteamCoexistenceMode.Manual => 2,
                _ => 0,
            };

            foreach (var slot in _slots)
            {
                PopulateBindingCombo(slot, GetBindingFromMap(config.Bindings, slot.Button));
            }

            var leftLayer = config.LeftTriggerHold ?? new TriggerHoldLayerConfig();
            LeftTriggerHoldSwitch.IsOn = leftLayer.Enabled;
            foreach (var slot in _leftLayerSlots)
            {
                PopulateBindingCombo(slot, GetBindingFromMap(leftLayer.Bindings, slot.Button));
            }

            var audioHaptics = config.AudioHaptics ?? new AudioHapticsConfig();
            if (AudioHapticsPathTextBox.FocusState == FocusState.Unfocused)
            {
                AudioHapticsPathTextBox.Text = audioHaptics.ExecutablePath ?? string.Empty;
            }

            AudioHapticsDisableLizardRescueCheckBox.IsChecked = audioHaptics.DisableLizardRescue;
        }
        finally
        {
            _suppressConfigEvents = previousSuppress;
        }

        UpdateBindingCountText();
        UpdateBlankLayoutHintBar();
    }

    private void UpdateBindingCountText()
    {
        BindingCountText.Text = "有效绑定 " + _uiConfig.CountEffectiveBindings().ToString(CultureInfo.InvariantCulture) + " 个";
        LeftLayerBindingCountText.Text = "LT 层有效绑定 " + _uiConfig.CountEffectiveLeftTriggerBindings().ToString(CultureInfo.InvariantCulture) + " 个";
    }

    private string? TryGetConfigSignature()
    {
        try
        {
            if (!File.Exists(_configStore.ConfigPath))
            {
                return null;
            }

            // 用内容哈希而不是时间戳判断变化：既能避免同一时刻两次保存的时钟精度问题，
            // 也不会因为文件时间被外部工具 touch 而误判为外部修改。
            var bytes = File.ReadAllBytes(_configStore.ConfigPath);
            return Convert.ToHexString(SHA256.HashData(bytes));
        }
        catch
        {
            return null;
        }
    }

    private void ConfigPollTimer_Tick(object? sender, object e)
    {
        RefreshFromExternalConfigIfChanged();
        if (!_exiting && AppWindow.IsVisible)
        {
            _ = RefreshAudioHapticsStatusAsync();
        }
    }

    /// <summary>
    /// 外部 Agent / CLI 改写 config.json 后：从磁盘重读并刷新界面（滑块、键位、共存策略），
    /// 同时请求引擎热重载。刷新过程中用 _suppressConfigEvents 屏蔽控件事件，绝不把旧界面值写回磁盘。
    /// </summary>
    private void RefreshFromExternalConfigIfChanged()
    {
        if (_exiting)
        {
            return;
        }

        var signature = TryGetConfigSignature();
        if (string.Equals(signature ?? string.Empty, _configSignature ?? string.Empty, StringComparison.Ordinal))
        {
            return;
        }

        _saveTimer.Stop();
        try
        {
            var result = _configStore.LoadWithResult();
            _uiConfig = result.Config.Clone();
            // autoStart 以计划任务实际状态为准（开关显示的是真实注册状态）。
            _uiConfig.AutoStart = AutoStartSwitch.IsOn;
            _configSignature = TryGetConfigSignature();
            ApplyConfigToUi(_uiConfig);
            _ = RefreshBlankLayoutHintAsync();
            _ = RefreshAudioHapticsStatusAsync();
            if (_engine.IsRunning)
            {
                _engine.ReloadConfig();
            }

            if (result.RecoveredFromCorruptFile)
            {
                AppendLog("检测到外部修改的配置损坏，已备份并回退默认配置：" + (result.BackupPath ?? "（未知备份路径）"));
                ShowNotice(InfoBarSeverity.Warning, "外部配置损坏，已回退默认值",
                    "原配置已备份到：" + (result.BackupPath ?? "（未知）"));
            }
            else if (result.CreatedDefaultFile)
            {
                AppendLog("检测到配置文件缺失，已重新生成默认配置并热重载。");
            }
            else if (result.MigratedFromV1)
            {
                AppendLog("检测到旧版 schemaVersion 1 配置：已无损迁移为 v3 并补齐右触摸板按压、View 与默认 LT 组合键。");
            }
            else if (result.MigratedFromV2)
            {
                AppendLog("检测到旧版 schemaVersion 2 配置：已无损迁移为 v3 并刷新 LT 组合键层配置。");
            }
            else
            {
                AppendLog("检测到外部配置修改，界面已刷新并热重载引擎。");
            }
        }
        catch (Exception ex)
        {
            AppendLog("读取外部配置失败（稍后重试）：" + ex.Message);
        }
    }

    private void ScheduleDebouncedSave()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void SaveDebounceTimer_Tick(object? sender, object e)
    {
        _saveTimer.Stop();
        if (_suppressConfigEvents || !_sliderChangePending)
        {
            return;
        }

        SaveUiConfigWith(
            _ => { },
            "灵敏度参数已保存并热重载（鼠标灵敏度 "
            + FormatNumber(MouseSensitivitySlider.Value)
            + "，滚轮灵敏度 "
            + FormatNumber(ScrollSensitivitySlider.Value)
            + "）。");
    }

    /// <summary>
    /// 以当前界面状态克隆配置、应用变更、原子保存并请求引擎热重载。
    /// 保存失败时回滚界面为磁盘中的 _uiConfig，避免显示与磁盘不一致。
    /// </summary>
    private bool SaveUiConfigWith(Action<AppConfig> mutate, string logMessage, bool reloadEngine = true)
    {
        // 保存前先确认磁盘上的 config.json 还是界面看到的那一份；
        // 若外部 Agent 刚刚改过，则放弃本次界面改动、载入外部配置，绝不覆盖外部修改。
        var diskSignature = TryGetConfigSignature();
        if (!string.Equals(diskSignature ?? string.Empty, _configSignature ?? string.Empty, StringComparison.Ordinal))
        {
            AppendLog("检测到配置文件已被外部修改，已放弃本次界面改动并载入磁盘上的新配置。");
            RefreshFromExternalConfigIfChanged();
            return false;
        }

        var next = _uiConfig.Clone();
        if (_sliderChangePending)
        {
            next.MouseSensitivity = MouseSensitivitySlider.Value;
            next.ScrollSensitivity = ScrollSensitivitySlider.Value;
        }

        mutate(next);

        _saveTimer.Stop();
        try
        {
            _configStore.Save(next);
        }
        catch (Exception ex)
        {
            AppendLog("保存配置失败：" + ex.Message);
            ShowNotice(InfoBarSeverity.Error, "保存配置失败", ex.Message);
            ApplyConfigToUi(_uiConfig);
            return false;
        }

        _uiConfig = next;
        _sliderChangePending = false;
        _configSignature = TryGetConfigSignature();

        if (reloadEngine && _engine.IsRunning)
        {
            try
            {
                _engine.ReloadConfig();
            }
            catch (Exception ex)
            {
                AppendLog("请求引擎热重载失败：" + ex.Message);
            }
        }

        UpdateBindingCountText();
        AppendLog(logMessage);
        return true;
    }

    private void MouseSensitivitySlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressConfigEvents)
        {
            return;
        }

        MouseSensitivityValueText.Text = FormatNumber(e.NewValue);
        _sliderChangePending = true;
        ScheduleDebouncedSave();
    }

    private void ScrollSensitivitySlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressConfigEvents)
        {
            return;
        }

        ScrollSensitivityValueText.Text = FormatNumber(e.NewValue);
        _sliderChangePending = true;
        ScheduleDebouncedSave();
    }

    private void InvertCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressConfigEvents)
        {
            return;
        }

        var vertical = InvertVerticalCheckBox.IsChecked == true;
        var horizontal = InvertHorizontalCheckBox.IsChecked == true;
        SaveUiConfigWith(
            config =>
            {
                config.InvertVerticalScroll = vertical;
                config.InvertHorizontalScroll = horizontal;
            },
            "滚轮反转设置已保存并热重载。");
    }

    private static string FormatHapticStrength(TrackpadHapticStrength strength)
    {
        return strength switch
        {
            TrackpadHapticStrength.Low => "轻柔",
            TrackpadHapticStrength.High => "明显",
            _ => "适中",
        };
    }

    private void TrackpadHapticsSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressConfigEvents)
        {
            return;
        }

        var enabled = TrackpadHapticsSwitch.IsOn;
        if (enabled == _uiConfig.TrackpadHapticsEnabled)
        {
            return;
        }

        var saved = SaveUiConfigWith(
            config => config.TrackpadHapticsEnabled = enabled,
            enabled ? "触控板震动反馈已开启并热重载。" : "触控板震动反馈已关闭并热重载。");
        if (saved)
        {
            TrackpadHapticsStrengthCombo.IsEnabled = enabled;
        }
        else
        {
            ApplyConfigToUi(_uiConfig);
        }
    }

    private void TrackpadHapticsStrengthCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressConfigEvents)
        {
            return;
        }

        var strength = TrackpadHapticsStrengthCombo.SelectedIndex switch
        {
            0 => TrackpadHapticStrength.Low,
            2 => TrackpadHapticStrength.High,
            _ => TrackpadHapticStrength.Medium,
        };
        if (strength == _uiConfig.TrackpadHapticsStrength)
        {
            return;
        }

        SaveUiConfigWith(
            config => config.TrackpadHapticsStrength = strength,
            "触控板震动强度已切换为：" + FormatHapticStrength(strength) + "，已保存并热重载。");
    }

    /// <summary>托盘菜单「左触控板自然滚动（反转垂直）」：一键切换 InvertVerticalScroll 并保存 + 热重载。</summary>
    private void ToggleNaturalScrollFromTray()
    {
        if (_exiting)
        {
            return;
        }

        var enabled = !_uiConfig.InvertVerticalScroll;
        var saved = SaveUiConfigWith(
            config => config.InvertVerticalScroll = enabled,
            enabled
                ? "托盘：已开启左触控板自然滚动（反转垂直滚轮），已保存并热重载。"
                : "托盘：已关闭左触控板自然滚动（恢复默认垂直滚轮方向），已保存并热重载。");
        if (saved)
        {
            ApplyConfigToUi(_uiConfig);
        }
    }

    /// <summary>托盘菜单「触控板震动反馈」：一键开关 TrackpadHapticsEnabled 并保存 + 热重载。</summary>
    private void ToggleTrackpadHapticsFromTray()
    {
        if (_exiting)
        {
            return;
        }

        var enabled = !_uiConfig.TrackpadHapticsEnabled;
        var saved = SaveUiConfigWith(
            config => config.TrackpadHapticsEnabled = enabled,
            enabled
                ? "托盘：已开启触控板震动反馈，已保存并热重载。"
                : "托盘：已关闭触控板震动反馈，已保存并热重载。");
        if (saved)
        {
            ApplyConfigToUi(_uiConfig);
        }
    }

    private void SteamModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressConfigEvents)
        {
            return;
        }

        var mode = SteamModeCombo.SelectedIndex switch
        {
            1 => SteamCoexistenceMode.OffOnlyInGame,
            2 => SteamCoexistenceMode.Manual,
            _ => SteamCoexistenceMode.OffWhileSteam,
        };

        if (mode == _uiConfig.SteamCoexistenceMode)
        {
            return;
        }

        var saved = SaveUiConfigWith(
            config => config.SteamCoexistenceMode = mode,
            mode switch
            {
                SteamCoexistenceMode.Manual => "Steam 共存策略已切换为：仅手动切换。",
                SteamCoexistenceMode.OffOnlyInGame => "Steam 共存策略已切换为：仅游戏时礼让（推荐配 Steam 桌面清零）。",
                _ => "Steam 共存策略已切换为：打开 Steam 时自动礼让。",
            });
        if (saved)
        {
            UpdateBlankLayoutHintBar();
            if (mode == SteamCoexistenceMode.OffOnlyInGame)
            {
                _ = RefreshBlankLayoutHintAsync();
            }
        }
    }

    private void BindingCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox combo)
        {
            HandleSlotComboSelectionChanged(combo, isLeftTriggerLayer: false);
        }
    }

    private void LeftLayerBindingCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox combo)
        {
            HandleSlotComboSelectionChanged(combo, isLeftTriggerLayer: true);
        }
    }

    private void HandleSlotComboSelectionChanged(ComboBox combo, bool isLeftTriggerLayer)
    {
        if (_suppressConfigEvents)
        {
            return;
        }

        var slot = FindSlotByCombo(isLeftTriggerLayer ? _leftLayerSlots : _slots, combo);
        if (slot is null || combo.SelectedItem is not ComboBoxItem item || item.Tag is not ActionBinding selected)
        {
            return;
        }

        var currentMap = isLeftTriggerLayer
            ? _uiConfig.LeftTriggerHold?.Bindings
            : _uiConfig.Bindings;
        if (GetBindingFromMap(currentMap, slot.Button) == selected)
        {
            return;
        }

        var logPrefix = isLeftTriggerLayer ? "LT 组合键已更新：" : "键位已更新：";
        var saved = SaveUiConfigWith(
            config =>
            {
                if (isLeftTriggerLayer)
                {
                    config.LeftTriggerHold ??= new TriggerHoldLayerConfig();
                    config.LeftTriggerHold.Bindings = WithUpdatedBinding(config.LeftTriggerHold.Bindings, slot.Button, selected);
                }
                else
                {
                    config.Bindings = WithUpdatedBinding(config.Bindings, slot.Button, selected);
                }
            },
            logPrefix + slot.Label + " → " + FormatBindingLabel(selected) + "，已热重载。");

        if (saved)
        {
            // 在 ComboBox 自己的 SelectionChanged 回调里重建 Items 有重入风险，排到下一轮消息再刷新。
            _dispatcherQueue.TryEnqueue(() =>
            {
                if (!_exiting)
                {
                    ApplyConfigToUi(_uiConfig);
                }
            });
        }
    }

    private void LeftTriggerHoldSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressConfigEvents)
        {
            return;
        }

        var enabled = LeftTriggerHoldSwitch.IsOn;
        if (enabled == (_uiConfig.LeftTriggerHold?.Enabled == true))
        {
            return;
        }

        var saved = SaveUiConfigWith(
            config =>
            {
                config.LeftTriggerHold ??= new TriggerHoldLayerConfig();
                config.LeftTriggerHold.Enabled = enabled;
            },
            enabled ? "左扳机（LT）组合键层已开启并热重载。" : "左扳机（LT）组合键层已关闭并热重载。");
        if (!saved)
        {
            ApplyConfigToUi(_uiConfig);
        }
    }

    private void ResetLeftLayerButton_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressConfigEvents)
        {
            return;
        }

        var saved = SaveUiConfigWith(
            config => config.LeftTriggerHold = DefaultConfig.CreateLeftTriggerHold(),
            "已恢复默认 LT 组合键（开启 LT 层，LT+B=Backspace、LT+A=Space）并热重载。");

        if (saved)
        {
            ApplyConfigToUi(_uiConfig);
        }
    }

    private void ResetBindingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressConfigEvents)
        {
            return;
        }

        var saved = SaveUiConfigWith(
            config => config.Bindings = DefaultConfig.CreateBindings(),
            "已恢复默认的 12 个键位（含右触摸板按压与 View 触摸键盘）并热重载。");

        if (saved)
        {
            ApplyConfigToUi(_uiConfig);
        }
    }

    private void ReloadButton_Click(object sender, RoutedEventArgs e)
    {
        if (_exiting)
        {
            return;
        }

        _saveTimer.Stop();
        try
        {
            var result = _configStore.LoadWithResult();
            _uiConfig = result.Config.Clone();
            _uiConfig.AutoStart = AutoStartSwitch.IsOn;
            _configSignature = TryGetConfigSignature();
            ApplyConfigToUi(_uiConfig);
            if (_engine.IsRunning)
            {
                _engine.ReloadConfig();
            }

            if (result.RecoveredFromCorruptFile)
            {
                AppendLog("配置损坏，已备份并回退默认配置：" + (result.BackupPath ?? "（未知备份路径）"));
                ShowNotice(InfoBarSeverity.Warning, "配置已回退默认值",
                    "原配置无法解析，已备份到：" + (result.BackupPath ?? "（未知）"));
            }
            else
            {
                AppendLog("已从磁盘重新加载配置并请求引擎热重载。");
                ShowNotice(InfoBarSeverity.Success, "配置已重载", _configStore.ConfigPath);
            }
        }
        catch (Exception ex)
        {
            AppendLog("重新加载配置失败：" + ex.Message);
            ShowNotice(InfoBarSeverity.Error, "重新加载配置失败", ex.Message);
        }
    }

    // ------------------------------------------------------------------
    // 引擎状态、暂停与日志
    // ------------------------------------------------------------------

    private void OnEngineStatusChanged(RuntimeStatus status)
    {
        // 引擎在工作线程触发 StatusChanged；一律用 DispatcherQueue.TryEnqueue 切回 UI 线程再改界面。
        _dispatcherQueue.TryEnqueue(() => HandleEngineStatusOnUiThread(status));
    }

    private void HandleEngineStatusOnUiThread(RuntimeStatus status)
    {
        if (_exiting)
        {
            return;
        }

        _latestStatus = status;
        ApplyStatusUi(status);
        LogStatusTransition(status);
        RefreshFromExternalConfigIfChanged();
    }

    private void ApplyStatusUi(RuntimeStatus status)
    {
        string badge;
        Color badgeColor;
        switch (status.State)
        {
            case RuntimeState.Active:
                badge = "运行中";
                badgeColor = Color.FromArgb(255, 22, 163, 74);
                break;
            case RuntimeState.YieldedToSteam:
                badge = "已礼让 Steam";
                badgeColor = Color.FromArgb(255, 217, 119, 6);
                break;
            case RuntimeState.Paused:
                badge = "已暂停";
                badgeColor = Color.FromArgb(255, 100, 116, 139);
                break;
            case RuntimeState.NoController:
                badge = "未连接手柄";
                badgeColor = Color.FromArgb(255, 37, 99, 235);
                break;
            case RuntimeState.Error:
                badge = "错误";
                badgeColor = Color.FromArgb(255, 220, 38, 38);
                break;
            default:
                badge = "未知状态";
                badgeColor = Color.FromArgb(255, 100, 116, 139);
                break;
        }

        StatusBadge.Background = new SolidColorBrush(badgeColor);
        StatusBadgeText.Text = badge;

        var message = status.LastMessage?.Trim() ?? string.Empty;
        StatusDetailText.Text = status.State switch
        {
            RuntimeState.Active => message.Length > 0
                ? message
                : "手柄已连接，正在把手柄输入映射为鼠标与键盘。",
            RuntimeState.YieldedToSteam => message.Length > 0
                ? message
                : "检测到 Steam 运行，已释放全部按键并让出控制权。",
            RuntimeState.Paused => message.Length > 0
                ? message
                : "已暂停接管，按键与手柄均已释放。",
            RuntimeState.NoController => message.Length > 0
                ? message
                : "未检测到已连接的 Steam Controller，等待手柄接入。",
            RuntimeState.Error => message.Length > 0 ? message : "引擎运行出错。",
            _ => message,
        };

        ControllerText.Text = status.State switch
        {
            RuntimeState.Active => string.IsNullOrWhiteSpace(status.ControllerName)
                ? "未知手柄"
                : status.ControllerName,
            RuntimeState.YieldedToSteam or RuntimeState.Paused => "已释放",
            RuntimeState.Error => string.IsNullOrWhiteSpace(status.ControllerName)
                ? "读取失败"
                : status.ControllerName,
            _ => "未连接",
        };

        SteamText.Text = status.SteamState switch
        {
            SteamState.NoSteam => "未运行",
            SteamState.SteamIdle => "已运行（桌面）",
            SteamState.InGame => "正在游戏中",
            _ => "未知",
        };

        if (status.InputBackend == InputBackendKind.VhfVirtualHid)
        {
            InputBackendText.Text = "VHF 虚拟 HID（穿透豆包 & UAC）";
            if (!string.IsNullOrWhiteSpace(status.VirtualHidVersion))
            {
                InputBackendDetailText.Text = $"驱动 v{status.VirtualHidVersion} 已就绪";
                InputBackendDetailText.Visibility = Visibility.Visible;
            }
            else
            {
                InputBackendDetailText.Text = string.Empty;
                InputBackendDetailText.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            InputBackendText.Text = "Win32 SendInput（降级）";
            if (!string.IsNullOrWhiteSpace(status.FallbackReason))
            {
                InputBackendDetailText.Text = status.FallbackReason;
                InputBackendDetailText.Visibility = Visibility.Visible;
            }
            else
            {
                InputBackendDetailText.Text = string.Empty;
                InputBackendDetailText.Visibility = Visibility.Collapsed;
            }
        }

        UpdatePauseButtonText();
        _tray?.SetTooltip(BuildTrayTooltip(status.State));
    }

    private static string BuildTrayTooltip(RuntimeState state)
    {
        return state switch
        {
            RuntimeState.Active => "Steam Controller 桌面鼠 · 运行中",
            RuntimeState.YieldedToSteam => "Steam Controller 桌面鼠 · 已礼让 Steam",
            RuntimeState.Paused => "Steam Controller 桌面鼠 · 已暂停",
            RuntimeState.NoController => "Steam Controller 桌面鼠 · 未连接手柄",
            RuntimeState.Error => "Steam Controller 桌面鼠 · 错误",
            _ => "Steam Controller 桌面鼠",
        };
    }

    private void LogStatusTransition(RuntimeStatus status)
    {
        var state = status.State;
        var message = status.LastMessage?.Trim() ?? string.Empty;
        var controller = status.ControllerName?.Trim() ?? string.Empty;

        if (_lastLoggedState != state)
        {
            var line = state switch
            {
                RuntimeState.Active => _lastLoggedState == RuntimeState.Paused
                    ? "已恢复接管：" + DisplayController(controller) + "。"
                    : _lastLoggedState == RuntimeState.YieldedToSteam
                        ? "Steam 已退出，已恢复接管：" + DisplayController(controller) + "。"
                        : "手柄已连接并开始接管：" + DisplayController(controller) + "。",
                RuntimeState.YieldedToSteam => "检测到 Steam 运行，已礼让 Steam（已释放全部按键与手柄）。",
                RuntimeState.Paused => message.Length == 0 || message == "已暂停"
                    ? "已暂停接管，已释放全部按键与手柄。"
                    : message.StartsWith("系统休眠", StringComparison.Ordinal)
                        ? "系统休眠：已暂停注入并释放全部按键与手柄。"
                        : "已暂停接管：" + message,
                RuntimeState.NoController => _lastLoggedState == RuntimeState.Active
                    ? "手柄已断开或未连接，已释放全部按键。"
                    : "未检测到已连接的 Steam Controller，等待手柄接入。",
                RuntimeState.Error => "引擎错误：" + (message.Length == 0 ? "未知错误" : message),
                _ => message,
            };

            if (line.Length > 0)
            {
                AppendLog(line);
            }
        }
        else if (state == RuntimeState.Active
                 && controller.Length > 0
                 && !string.Equals(controller, _lastLoggedController, StringComparison.Ordinal))
        {
            AppendLog("当前手柄：" + controller);
        }
        else if (message.Length > 0
                 && !string.Equals(message, _lastLoggedMessage, StringComparison.Ordinal))
        {
            AppendLog("引擎提示：" + message);
        }

        _lastLoggedState = state;
        _lastLoggedMessage = message;
        _lastLoggedController = controller;

        if (_lastLoggedBackend != status.InputBackend
            || !string.Equals(_lastLoggedFallbackReason, status.FallbackReason, StringComparison.Ordinal))
        {
            if (status.InputBackend == InputBackendKind.VhfVirtualHid)
            {
                var ver = string.IsNullOrWhiteSpace(status.VirtualHidVersion)
                    ? string.Empty
                    : "（驱动 v" + status.VirtualHidVersion + "）";
                AppendLog("输入后端：已启用 VHF 虚拟 HID 驱动" + ver + "，可穿透豆包与 UAC 安全桌面。");
            }
            else
            {
                var reason = string.IsNullOrWhiteSpace(status.FallbackReason)
                    ? string.Empty
                    : "（原因：" + status.FallbackReason + "）";
                AppendLog("输入后端：当前使用 Win32 SendInput 降级模式" + reason + "。");
            }

            _lastLoggedBackend = status.InputBackend;
            _lastLoggedFallbackReason = status.FallbackReason;
        }
    }

    private static string DisplayController(string controller)
    {
        return string.IsNullOrWhiteSpace(controller) ? "未知手柄" : controller;
    }

    private void PauseToggleButton_Click(object sender, RoutedEventArgs e)
    {
        TogglePause();
    }

    private void TogglePause()
    {
        if (_exiting)
        {
            return;
        }

        if (_engine.IsPaused)
        {
            _engine.Resume();
            AppendLog("已请求恢复接管。");
        }
        else
        {
            _engine.Pause();
            AppendLog("已请求暂停接管：正在释放全部按键与手柄。");
        }

        UpdatePauseButtonText();
    }

    private void UpdatePauseButtonText()
    {
        var paused = _engine.IsPaused || _latestStatus?.State == RuntimeState.Paused;
        PauseToggleButton.Content = paused ? "恢复接管" : "暂停接管";
    }

    private void AppendLog(string message)
    {
        _logItems.Add(new LogItem { Text = "[" + DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "] " + message });
        while (_logItems.Count > MaxLogEntries)
        {
            _logItems.RemoveAt(0);
        }

        if (LogList is not null && _logItems.Count > 0)
        {
            try
            {
                LogList.ScrollIntoView(_logItems[^1]);
            }
            catch
            {
                // 列表尚未完成布局时忽略滚动失败。
            }
        }
    }

    private void ShowNotice(InfoBarSeverity severity, string title, string message)
    {
        NoticeBar.Severity = severity;
        NoticeBar.Title = title;
        NoticeBar.Message = message;
        NoticeBar.IsOpen = true;
    }

    // ------------------------------------------------------------------
    // 开机自启（计划任务）
    // ------------------------------------------------------------------

    private async Task InitializeAutoStartStateAsync()
    {
        var enabled = _uiConfig.AutoStart;
        string? error = null;
        try
        {
            var exePath = GetExecutablePath();
            enabled = await Task.Run(() => new ScheduledTaskAutoStart(exePath).IsEnabled());
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        if (_exiting)
        {
            return;
        }

        _suppressConfigEvents = true;
        try
        {
            AutoStartSwitch.IsOn = enabled;
        }
        finally
        {
            _suppressConfigEvents = false;
        }

        AutoStartSwitch.IsEnabled = true;

        if (error is not null)
        {
            AppendLog("查询开机自启计划任务失败：" + error);
            return;
        }

        // 以计划任务真实状态为准；同步内存中的标志，之后任意保存都会写出真实状态。
        var previousIntent = _uiConfig.AutoStart;
        _uiConfig.AutoStart = enabled;
        if (enabled != previousIntent)
        {
            AppendLog(enabled
                ? "检测到开机自启计划任务已注册，开关已按实际状态同步为开启。"
                : "开机自启计划任务当前未注册，开关已按实际状态同步为关闭。");
        }
    }

    private async void AutoStartSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suppressConfigEvents || _autoStartOperationInProgress)
        {
            return;
        }

        var wanted = AutoStartSwitch.IsOn;
        _autoStartOperationInProgress = true;
        AutoStartSwitch.IsEnabled = false;
        try
        {
            AutoStartOperationResult result;
            try
            {
                var exePath = GetExecutablePath();
                result = await Task.Run(() => ApplyScheduledTaskAutoStart(exePath, wanted));
            }
            catch (Exception ex)
            {
                AppendLog((wanted ? "启用" : "关闭") + "开机静默自启失败：" + ex.Message);
                ShowNotice(InfoBarSeverity.Error, "开机自启设置失败",
                    ex.Message + "\n请确认当前以管理员身份运行。");
                SetAutoStartSwitchSilently(!wanted);
                return;
            }

            if (result.LegacyCleanupError is not null)
            {
                AppendLog("清理旧版 HKCU\\Run 自启项失败：" + result.LegacyCleanupError);
            }

            string log;
            if (wanted)
            {
                log = result.LegacyCleaned
                    ? "已启用开机静默自启（计划任务 HighestAvailable + --minimized），并清理旧版 HKCU\\Run 自启项。"
                    : "已启用开机静默自启（计划任务 HighestAvailable + --minimized）。";
            }
            else
            {
                log = result.LegacyCleaned
                    ? "已关闭开机静默自启：已移除计划任务并清理旧版 HKCU\\Run 自启项。"
                    : "已关闭开机静默自启：已移除计划任务。";
            }

            var saved = SaveUiConfigWith(config => config.AutoStart = wanted, log, reloadEngine: false);
            SetAutoStartSwitchSilently(wanted);
            if (saved)
            {
                ShowNotice(
                    InfoBarSeverity.Success,
                    "开机自启已更新",
                    wanted ? "已注册计划任务，下次登录将静默驻留系统托盘。" : "已移除计划任务，下次登录不再自动启动。");
            }
        }
        finally
        {
            _autoStartOperationInProgress = false;
            AutoStartSwitch.IsEnabled = true;
        }
    }

    private static AutoStartOperationResult ApplyScheduledTaskAutoStart(string exePath, bool enabled)
    {
        var task = new ScheduledTaskAutoStart(exePath);
        if (enabled)
        {
            task.Enable();
        }
        else
        {
            task.Disable();
        }

        // 开启时同时清理旧版 HKCU\Run，避免计划任务与注册表自启重复拉起；关闭时也顺手清掉。
        var legacyCleaned = false;
        string? legacyError = null;
        try
        {
            var legacy = new AutoStartManager(exePath);
            if (legacy.CurrentValue is not null)
            {
                legacy.Disable();
                legacyCleaned = true;
            }
        }
        catch (Exception ex)
        {
            legacyError = ex.Message;
        }

        return new AutoStartOperationResult(legacyCleaned, legacyError);
    }

    private void SetAutoStartSwitchSilently(bool value)
    {
        _suppressConfigEvents = true;
        try
        {
            AutoStartSwitch.IsOn = value;
        }
        finally
        {
            _suppressConfigEvents = false;
        }
    }

    private static string GetExecutablePath()
    {
        var path = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        return Path.Combine(AppContext.BaseDirectory, "DeskMouse.exe");
    }

    // ------------------------------------------------------------------
    // Steam 模板同步与 Agent 接入
    // ------------------------------------------------------------------

    private async void InspectSteamButton_Click(object sender, RoutedEventArgs e)
    {
        if (_syncBusy || _exiting)
        {
            return;
        }

        _syncBusy = true;
        UpdateSyncUiBusyState();
        try
        {
            // 只读巡检走后台线程，避免解析多个 VDF 时卡住界面。
            var report = await Task.Run(() => SteamVdfSyncService.InspectCurrentDesktopLayouts());
            if (_exiting)
            {
                return;
            }

            HideSyncConfirm();
            ShowSteamResult(FormatInspectionReport(report));
            _steamLayoutIsBlank = TryReadBlankLayoutState(report);
            UpdateBlankLayoutHintBar();
            AppendLog(report.SteamDirectoryExists
                ? "Steam 布局检查完成（只读）：当前布局 " + report.KeySummaries.Count + " 个键位摘要，共 " + report.Layouts.Count + " 个布局。"
                : "Steam 布局检查：未找到 Steam 安装目录。");

            if (report.Warnings.Count > 0)
            {
                ShowNotice(InfoBarSeverity.Warning, "Steam 布局检查提示", report.Warnings[0]);
            }
        }
        catch (Exception ex)
        {
            if (!_exiting)
            {
                AppendLog("Steam 布局检查失败：" + ex.Message);
                HideSyncConfirm();
                ShowSteamResult("【Steam 布局检查失败】\n" + ex.Message);
                ShowNotice(InfoBarSeverity.Error, "Steam 布局检查失败", ex.Message);
            }
        }
        finally
        {
            _syncBusy = false;
            UpdateSyncUiBusyState();
        }
    }

    private async void SyncSteamButton_Click(object sender, RoutedEventArgs e)
    {
        await PreviewSteamSyncAsync(SteamTemplateMode.Mapped);
    }

    private async void SyncBlankSteamButton_Click(object sender, RoutedEventArgs e)
    {
        await PreviewSteamSyncAsync(SteamTemplateMode.BlankPassthrough);
    }

    /// <summary>
    /// 生成 Steam 模板预览（不写盘）：mapped 需要当前 10 个槽位都可精确映射；
    /// blank 全清零布局不依赖键位，只需要真实的 desktop_neptune.vdf 基线。
    /// </summary>
    private async Task PreviewSteamSyncAsync(SteamTemplateMode templateMode)
    {
        if (_syncBusy || _exiting)
        {
            return;
        }

        SteamSyncProfile profile;
        if (templateMode == SteamTemplateMode.Mapped)
        {
            if (!TryBuildSteamProfile(out var built, out var error))
            {
                HideSyncConfirm();
                ShowSteamResult("【无法同步，尚未写入】\n" + error);
                AppendLog("Steam 模板同步未开始：当前配置存在无法映射到 Steam 的键位。");
                ShowNotice(InfoBarSeverity.Warning, "当前配置无法同步到 Steam", FirstLine(error));
                return;
            }

            profile = built;
        }
        else
        {
            profile = SteamSyncProfile.CreateDefault();
            profile.TemplateTitle = SteamSyncProfile.BlankTemplateTitle;
        }

        _syncBusy = true;
        UpdateSyncUiBusyState();
        try
        {
            // 先 dry-run：只生成文本、返回差异摘要与目标路径，不创建目录、不写任何文件。
            var result = await Task.Run(() =>
                SteamVdfSyncService.SyncTemplateToSteam(profile, dryRun: true, mode: templateMode));
            if (_exiting)
            {
                return;
            }

            _pendingSyncMode = templateMode;
            ShowSteamResult(FormatSyncResult(result, written: false), showConfirm: true);
            SyncConfirmHint.Text = templateMode == SteamTemplateMode.BlankPassthrough
                ? "清零布局预览完成，尚未写入。确认后写入 controller_triton_desk_mouse_blank.vdf。"
                : SteamSyncPreviewHint;
            AppendLog(templateMode == SteamTemplateMode.BlankPassthrough
                ? "已生成 Steam 清零布局预览（尚未写入）。"
                : "已生成 Steam 模板同步预览（尚未写入）。");
        }
        catch (Exception ex)
        {
            if (!_exiting)
            {
                AppendLog("Steam 模板同步预览失败：" + ex.Message);
                HideSyncConfirm();
                ShowSteamResult("【Steam 模板同步预览失败】\n" + ex.Message);
                ShowNotice(InfoBarSeverity.Error, "Steam 模板同步预览失败", ex.Message);
            }
        }
        finally
        {
            _syncBusy = false;
            UpdateSyncUiBusyState();
        }
    }

    private async void ConfirmSyncButton_Click(object sender, RoutedEventArgs e)
    {
        if (_syncBusy || _exiting)
        {
            return;
        }

        await WriteSteamTemplateAsync(_pendingSyncMode);
    }

    private void CancelSyncButton_Click(object sender, RoutedEventArgs e)
    {
        HideSyncConfirm();
        AppendLog("已取消 Steam 模板写入（预览未写入任何文件）。");
    }

    private async Task SyncFromTrayAsync()
    {
        if (_exiting)
        {
            return;
        }

        // 托盘菜单的「同步配置到 Steam 模板」直接写入，并顺手把主窗口带到前台查看结果。
        ShowMainWindow();
        if (_syncBusy)
        {
            AppendLog("已有 Steam 同步任务在进行中，请稍候。");
            return;
        }

        await WriteSteamTemplateAsync(SteamTemplateMode.Mapped);
    }

    private async Task WriteSteamTemplateAsync(SteamTemplateMode templateMode)
    {
        SteamSyncProfile profile;
        if (templateMode == SteamTemplateMode.Mapped)
        {
            if (!TryBuildSteamProfile(out var built, out var error))
            {
                HideSyncConfirm();
                ShowSteamResult("【无法同步，尚未写入】\n" + error);
                AppendLog("Steam 模板同步未开始：当前配置存在无法映射到 Steam 的键位。");
                ShowNotice(InfoBarSeverity.Warning, "当前配置无法同步到 Steam", FirstLine(error));
                return;
            }

            profile = built;
        }
        else
        {
            profile = SteamSyncProfile.CreateDefault();
            profile.TemplateTitle = SteamSyncProfile.BlankTemplateTitle;
        }

        _syncBusy = true;
        UpdateSyncUiBusyState();
        try
        {
            var result = await Task.Run(() =>
                SteamVdfSyncService.SyncTemplateToSteam(profile, dryRun: false, mode: templateMode));
            if (_exiting)
            {
                return;
            }

            HideSyncConfirm();
            ShowSteamResult(FormatSyncResult(result, written: true));
            AppendLog("Steam 模板已同步并校验：" + result.TargetPath);
            ShowNotice(
                result.Verified ? InfoBarSeverity.Success : InfoBarSeverity.Warning,
                result.Verified ? "Steam 模板已同步" : "Steam 模板已写入但校验未通过",
                result.TargetPath);
            _ = RefreshBlankLayoutHintAsync();
        }
        catch (Exception ex)
        {
            if (!_exiting)
            {
                HideSyncConfirm();
                ShowSteamResult("【Steam 模板同步失败】\n" + ex.Message);
                AppendLog("Steam 模板同步失败：" + ex.Message);
                ShowNotice(InfoBarSeverity.Error, "Steam 模板同步失败", ex.Message);
            }
        }
        finally
        {
            _syncBusy = false;
            UpdateSyncUiBusyState();
        }
    }

    private void UpdateSyncUiBusyState()
    {
        SyncProgressRing.IsActive = _syncBusy;
        InspectSteamButton.IsEnabled = !_syncBusy;
        SyncSteamButton.IsEnabled = !_syncBusy;
        SyncBlankSteamButton.IsEnabled = !_syncBusy;
        ConfirmSyncButton.IsEnabled = !_syncBusy;
    }

    private void ShowSteamResult(string text, bool showConfirm = false)
    {
        SteamResultText.Text = text;
        SteamResultPanel.Visibility = Visibility.Visible;
        SyncConfirmPanel.Visibility = showConfirm ? Visibility.Visible : Visibility.Collapsed;
    }

    private void HideSyncConfirm()
    {
        SyncConfirmPanel.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 仅当共存策略是 OffOnlyInGame 且已检测到当前 Steam 桌面布局“不是清零布局”时，
    /// 才显示醒目中文提示条（未安装 Steam / 检测失败时保持隐藏，不误报）。
    /// </summary>
    private void UpdateBlankLayoutHintBar()
    {
        BlankLayoutHintBar.IsOpen = _uiConfig.SteamCoexistenceMode == SteamCoexistenceMode.OffOnlyInGame
                                    && _steamLayoutIsBlank == false;
    }

    private static bool? TryReadBlankLayoutState(SteamDesktopLayoutReport report)
    {
        if (!report.SteamDirectoryExists || string.IsNullOrEmpty(report.EffectiveLayoutPath))
        {
            return null;
        }

        return report.EffectiveLayoutIsBlank;
    }

    /// <summary>
    /// 后台只读巡检当前 Steam 桌面布局是否为清零布局；供 OffOnlyInGame 的提示条使用。
    /// 绝不阻塞 UI 线程，失败只记日志。
    /// </summary>
    private async Task RefreshBlankLayoutHintAsync()
    {
        if (_exiting)
        {
            return;
        }

        if (_uiConfig.SteamCoexistenceMode != SteamCoexistenceMode.OffOnlyInGame)
        {
            _steamLayoutIsBlank = null;
            UpdateBlankLayoutHintBar();
            return;
        }

        if (_blankLayoutCheckRunning)
        {
            _blankLayoutCheckQueued = true;
            return;
        }

        _blankLayoutCheckRunning = true;
        try
        {
            var report = await Task.Run(() => SteamVdfSyncService.InspectCurrentDesktopLayouts());
            if (_exiting)
            {
                return;
            }

            _steamLayoutIsBlank = TryReadBlankLayoutState(report);
            UpdateBlankLayoutHintBar();
        }
        catch (Exception ex)
        {
            if (!_exiting)
            {
                AppendLog("检查 Steam 桌面布局是否为清零布局失败：" + ex.Message);
            }
        }
        finally
        {
            _blankLayoutCheckRunning = false;
            if (_blankLayoutCheckQueued)
            {
                _blankLayoutCheckQueued = false;
                _ = RefreshBlankLayoutHintAsync();
            }
        }
    }

    /// <summary>
    /// 把当前配置的 10 个 Steam 模板槽位转成 SteamSyncProfile；若存在「未绑定」或
    /// Steam 无法 1:1 精确映射的动作，返回逐项中文原因，绝不猜测写入。
    /// </summary>
    private bool TryBuildSteamProfile(
        [NotNullWhen(true)] out SteamSyncProfile? profile, out string error)
    {
        profile = null;
        error = string.Empty;

        var bindings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var problems = new List<string>();

        foreach (var (input, button) in SteamSyncSlots)
        {
            var slot = FindSlotByButton(button);
            if (slot is null)
            {
                continue;
            }

            var binding = GetBindingFromMap(_uiConfig.Bindings, button);
            if (binding.IsNone)
            {
                problems.Add("• " + slot.Label + "（" + input + "）当前为「未绑定」");
                continue;
            }

            var action = ToSteamAction(binding);
            if (!SteamKeyTokenMap.TryMapAction(action, out _))
            {
                var note = SteamKeyTokenMap.TryDescribe(action, out var mapping)
                    ? mapping.Note
                    : "Steam 没有可精确映射的键名 token";
                problems.Add("• " + slot.Label + "（" + input + "）→「" + FormatBindingLabel(binding) + "」：" + note);
                continue;
            }

            bindings[input] = action;
        }

        if (problems.Count > 0)
        {
            error = "以下槽位无法写入 Steam 模板：\n"
                    + string.Join("\n", problems)
                    + "\n\nSteam 模板只接受 10 个主要槽位，且每个动作都必须能精确映射为 Steam 的按键 token。"
                    + "\n请先改成默认键位或其它受支持的动作（鼠标左/右/中键、Enter、Esc、右 Ctrl、方向键、Backspace、Space、Tab、音量±），再重试。";
            return false;
        }

        var built = SteamSyncProfile.CreateDefault();
        built.Bindings = bindings;
        profile = built;
        return true;
    }

    private SlotEditor? FindSlotByButton(ControllerButton button)
    {
        foreach (var slot in _slots)
        {
            if (slot.Button == button)
            {
                return slot;
            }
        }

        return null;
    }

    private static string ToSteamAction(ActionBinding binding)
    {
        if (binding.IsNone)
        {
            return "None";
        }

        return binding.Kind switch
        {
            ActionKind.MouseButton => "MouseButton:" + binding.Value,
            ActionKind.Key => "Key:" + binding.Value,
            ActionKind.SystemAction => "SystemAction:" + binding.Value,
            _ => "None",
        };
    }

    private static string FormatInspectionReport(SteamDesktopLayoutReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("【Steam 布局检查 · 只读，不修改任何文件】");
        if (string.IsNullOrEmpty(report.SteamDirectory))
        {
            sb.AppendLine("Steam 安装目录：未找到。");
        }
        else
        {
            sb.AppendLine("Steam 安装目录：" + report.SteamDirectory + (report.SteamDirectoryExists ? "" : "（不存在）"));
        }

        if (!report.SteamDirectoryExists)
        {
            AppendList(sb, "提示", report.Warnings);
            return sb.ToString().TrimEnd();
        }

        sb.AppendLine(report.CurrentAccountId is null
            ? "当前账号：无法确定"
            : "当前账号：" + (report.CurrentAccountName ?? "（未知名称）") + "（" + report.CurrentAccountId + "）");
        if (!string.IsNullOrEmpty(report.ConfigDirectory))
        {
            sb.AppendLine("当前账号配置目录：" + report.ConfigDirectory);
        }

        sb.AppendLine("controller_triton 配置集：" + (report.TritonConfigSetPresent ? "存在" : "未找到")
                      + (report.TritonConfigSetHas413080Entry ? "，包含 413080 桌面配置条目" : "，没有 413080 条目"));
        sb.AppendLine("当前桌面布局：" + (report.EffectiveLayoutPath ?? "未找到"));
        if (!string.IsNullOrEmpty(report.ActualControllerType))
        {
            sb.AppendLine("布局控制器类型：" + report.ActualControllerType
                          + (report.EffectiveLayoutIsTriton ? "（符合 controller_triton）" : "（不是 controller_triton）"));
        }

        var effectiveLayout = report.Layouts.FirstOrDefault(layout =>
            string.Equals(layout.Path, report.EffectiveLayoutPath, StringComparison.OrdinalIgnoreCase));
        if (effectiveLayout is not null)
        {
            sb.AppendLine("分组：共 " + effectiveLayout.GroupCount + " 个，非 disabled " + effectiveLayout.EnabledGroupCount
                          + " 个；是否事实上清零：" + (effectiveLayout.IsEffectivelyBlank ? "是" : "否"));
        }

        sb.AppendLine("扫描：configset " + report.ConfigSets.Count + " 个，413080 布局 " + report.Layouts.Count + " 个。");

        if (report.KeySummaries.Count > 0)
        {
            sb.AppendLine("Default 预设键位摘要：");
            foreach (var summary in report.KeySummaries)
            {
                sb.AppendLine("  · " + summary.Input + "：" + summary.BindingText
                              + (summary.IsMapped ? "" : "（未精确映射）"));
            }
        }

        AppendList(sb, "警告", report.Warnings);
        AppendList(sb, "不支持项", report.UnsupportedItems);
        return sb.ToString().TrimEnd();
    }

    private static string FormatSyncResult(SteamSyncResult result, bool written)
    {
        var sb = new StringBuilder();
        sb.AppendLine(written ? "【Steam 模板 · 已写入并校验】" : "【Steam 模板 · 同步预览（尚未写入）】");
        sb.AppendLine("模板模式：" + (result.TemplateMode == SteamTemplateMode.BlankPassthrough
            ? "blank（全清零透传布局，配仅游戏时礼让 OffOnlyInGame）"
            : "mapped（同步布局，配开 Steam 即礼让 OffWhileSteam）"));
        sb.AppendLine("结果路径：" + result.TargetPath);
        sb.AppendLine("写入状态：" + (result.Written ? "已写入" : "预览未写入")
                      + " · " + (result.Verified ? "校验通过" : "校验未通过"));
        sb.AppendLine("基线来源：" + result.BaselineSource);
        sb.AppendLine("变更摘要：");
        sb.AppendLine(result.DiffSummary);
        AppendList(sb, "警告", result.Warnings);

        sb.AppendLine(written
            ? "在 Steam 中选择模板的步骤："
            : "确认写入后，在 Steam 中选择模板的步骤：");
        var shown = 0;
        foreach (var step in result.NextStepGuide)
        {
            if (shown >= 3)
            {
                break;
            }

            sb.AppendLine(step);
            shown++;
        }

        if (result.NextStepGuide.Count > 3)
        {
            sb.AppendLine("补充：" + result.NextStepGuide[3]);
        }

        return sb.ToString().TrimEnd();
    }

    private static void AppendList(StringBuilder sb, string title, IReadOnlyList<string> items)
    {
        if (items.Count == 0)
        {
            return;
        }

        sb.AppendLine(title + "：");
        foreach (var item in items)
        {
            sb.AppendLine("  - " + item);
        }
    }

    private static string FirstLine(string text)
    {
        var index = text.IndexOf('\n');
        return (index >= 0 ? text.Substring(0, index) : text).Trim();
    }

    private void OpenConfigDirectoryButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var directory = Path.GetDirectoryName(_configStore.ConfigPath);
            if (string.IsNullOrEmpty(directory))
            {
                return;
            }

            Directory.CreateDirectory(directory);
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + directory + "\"")
            {
                UseShellExecute = true,
            });
            AppendLog("已打开配置目录：" + directory);
        }
        catch (Exception ex)
        {
            AppendLog("打开配置目录失败：" + ex.Message);
            ShowNotice(InfoBarSeverity.Error, "打开配置目录失败", ex.Message);
        }
    }

    // ------------------------------------------------------------------
    // 音频转震动驱动联动
    // ------------------------------------------------------------------

    private bool IsAudioHapticsRunningForTray()
    {
        try
        {
            var audioConfig = (_uiConfig.AudioHaptics ?? new AudioHapticsConfig()).Clone();
            var status = _audioHapticsManager.GetStatus(audioConfig);
            _latestAudioHapticsStatus = status;
            return status.IsRunning;
        }
        catch
        {
            return _latestAudioHapticsStatus?.IsRunning ?? false;
        }
    }

    private async Task RefreshAudioHapticsStatusAsync(bool logResult = false)
    {
        if (_exiting || _audioHapticsRefreshRunning)
        {
            return;
        }

        _audioHapticsRefreshRunning = true;
        try
        {
            var audioConfig = (_uiConfig.AudioHaptics ?? new AudioHapticsConfig()).Clone();
            var status = await Task.Run(() => _audioHapticsManager.GetStatus(audioConfig));
            if (_exiting)
            {
                return;
            }

            _latestAudioHapticsStatus = status;
            ApplyAudioHapticsStatusUi(status);
            if (logResult)
            {
                AppendLog("音频转震动状态：" + status.Message);
            }
        }
        catch (Exception ex)
        {
            if (!_exiting && logResult)
            {
                AppendLog("刷新音频转震动状态失败：" + ex.Message);
            }
        }
        finally
        {
            _audioHapticsRefreshRunning = false;
        }
    }

    private void ApplyAudioHapticsStatusUi(AudioHapticsStatus status)
    {
        if (status.IsRunning)
        {
            AudioHapticsStatusText.Text = status.Pid is int pid
                ? $"运行中 (PID {pid})"
                : "运行中";
            AudioHapticsStatusBadge.Background = new SolidColorBrush(Color.FromArgb(255, 22, 163, 74));
            AudioHapticsStatusText.Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255));
        }
        else if (!status.FileExists)
        {
            AudioHapticsStatusText.Text = "未找到程序";
            AudioHapticsStatusBadge.Background = new SolidColorBrush(Color.FromArgb(255, 217, 119, 6));
            AudioHapticsStatusText.Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255));
        }
        else
        {
            AudioHapticsStatusText.Text = "已停止";
            AudioHapticsStatusBadge.Background = new SolidColorBrush(Color.FromArgb(255, 100, 116, 139));
            AudioHapticsStatusText.Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255));
        }

        AudioHapticsUsbpcapBar.IsOpen = status.HasAutoInstallUsbpcapWarning;
        AudioHapticsMessageText.Text = status.Message;

        StartAudioHapticsButton.IsEnabled = !_audioHapticsBusy && !status.IsRunning;
        StopAudioHapticsButton.IsEnabled = !_audioHapticsBusy && status.IsRunning;
        RefreshAudioHapticsButton.IsEnabled = !_audioHapticsBusy;
        BrowseAudioHapticsButton.IsEnabled = !_audioHapticsBusy;
        SaveAudioHapticsPathButton.IsEnabled = !_audioHapticsBusy;
    }

    private void BrowseAudioHapticsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_exiting || _audioHapticsBusy)
        {
            return;
        }

        var selected = PickExecutableWithWin32Dialog(AudioHapticsPathTextBox.Text);
        if (string.IsNullOrWhiteSpace(selected))
        {
            return;
        }

        AudioHapticsPathTextBox.Text = selected;
        var saved = SaveUiConfigWith(
            config =>
            {
                config.AudioHaptics ??= new AudioHapticsConfig();
                config.AudioHaptics.ExecutablePath = selected;
            },
            "已选择并保存音频转震动路径：" + selected,
            reloadEngine: false);
        if (saved)
        {
            _ = RefreshAudioHapticsStatusAsync();
        }
    }

    private void SaveAudioHapticsPathButton_Click(object sender, RoutedEventArgs e)
    {
        if (_exiting || _audioHapticsBusy)
        {
            return;
        }

        var path = (AudioHapticsPathTextBox.Text ?? string.Empty).Trim();
        AudioHapticsPathTextBox.Text = path;
        var saved = SaveUiConfigWith(
            config =>
            {
                config.AudioHaptics ??= new AudioHapticsConfig();
                config.AudioHaptics.ExecutablePath = path;
            },
            path.Length == 0
                ? "已清空音频转震动路径配置。"
                : "已保存音频转震动路径：" + path,
            reloadEngine: false);
        if (saved)
        {
            ShowNotice(InfoBarSeverity.Success, "音频转震动路径已保存", path.Length == 0 ? "已清空路径。" : path);
            _ = RefreshAudioHapticsStatusAsync();
        }
    }

    private void AudioHapticsDisableLizardRescueCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressConfigEvents || _exiting)
        {
            return;
        }

        var enabled = AudioHapticsDisableLizardRescueCheckBox.IsChecked == true;
        var saved = SaveUiConfigWith(
            config =>
            {
                config.AudioHaptics ??= new AudioHapticsConfig();
                config.AudioHaptics.DisableLizardRescue = enabled;
            },
            enabled
                ? "已开启 SC_LIZARD_RESCUE=0 注入（避免 8 秒兜底干扰 Steam Input）。"
                : "已关闭 SC_LIZARD_RESCUE=0 注入。",
            reloadEngine: false);
        if (!saved)
        {
            ApplyConfigToUi(_uiConfig);
        }
    }

    private async void StartAudioHapticsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_exiting || _audioHapticsBusy)
        {
            return;
        }

        var pathText = (AudioHapticsPathTextBox.Text ?? string.Empty).Trim();
        var currentSaved = _uiConfig.AudioHaptics?.ExecutablePath ?? string.Empty;
        if (!string.Equals(pathText, currentSaved, StringComparison.Ordinal))
        {
            if (!SaveUiConfigWith(
                    config =>
                    {
                        config.AudioHaptics ??= new AudioHapticsConfig();
                        config.AudioHaptics.ExecutablePath = pathText;
                    },
                    pathText.Length == 0
                        ? "已保存音频转震动路径（空）。"
                        : "已保存音频转震动路径：" + pathText,
                    reloadEngine: false))
            {
                return;
            }
        }

        await ExecuteAudioHapticsActionAsync(start: true, fromTray: false);
    }

    private async void StopAudioHapticsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_exiting || _audioHapticsBusy)
        {
            return;
        }

        await ExecuteAudioHapticsActionAsync(start: false, fromTray: false);
    }

    private void RefreshAudioHapticsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_exiting || _audioHapticsBusy)
        {
            return;
        }

        _ = RefreshAudioHapticsStatusAsync(logResult: true);
    }

    private async Task ToggleAudioHapticsFromTrayAsync()
    {
        if (_exiting || _audioHapticsBusy)
        {
            return;
        }

        var audioConfig = (_uiConfig.AudioHaptics ?? new AudioHapticsConfig()).Clone();
        var current = await Task.Run(() => _audioHapticsManager.GetStatus(audioConfig));
        if (_exiting)
        {
            return;
        }

        await ExecuteAudioHapticsActionAsync(start: !current.IsRunning, fromTray: true);
    }

    private async Task ExecuteAudioHapticsActionAsync(bool start, bool fromTray)
    {
        _audioHapticsBusy = true;
        UpdateAudioHapticsBusyState();
        try
        {
            var audioConfig = (_uiConfig.AudioHaptics ?? new AudioHapticsConfig()).Clone();
            var result = await Task.Run(() =>
                start ? _audioHapticsManager.Start(audioConfig) : _audioHapticsManager.Stop(audioConfig));
            if (_exiting)
            {
                return;
            }

            _latestAudioHapticsStatus = result;
            ApplyAudioHapticsStatusUi(result);
            var prefix = fromTray ? "托盘 · " : string.Empty;
            AppendLog(prefix + result.Message);

            if (start && !result.IsRunning)
            {
                ShowNotice(InfoBarSeverity.Warning, "无法启动音频转震动", result.Message);
            }
            else if (!start && result.IsRunning)
            {
                ShowNotice(InfoBarSeverity.Warning, "关闭音频转震动未完成", result.Message);
            }
        }
        catch (Exception ex)
        {
            if (!_exiting)
            {
                AppendLog((start ? "启动" : "关闭") + "音频转震动异常：" + ex.Message);
                ShowNotice(InfoBarSeverity.Error, "音频转震动操作失败", ex.Message);
            }
        }
        finally
        {
            _audioHapticsBusy = false;
            UpdateAudioHapticsBusyState();
        }
    }

    private void UpdateAudioHapticsBusyState()
    {
        if (_latestAudioHapticsStatus is not null)
        {
            ApplyAudioHapticsStatusUi(_latestAudioHapticsStatus);
            return;
        }

        StartAudioHapticsButton.IsEnabled = !_audioHapticsBusy;
        StopAudioHapticsButton.IsEnabled = !_audioHapticsBusy;
        RefreshAudioHapticsButton.IsEnabled = !_audioHapticsBusy;
        BrowseAudioHapticsButton.IsEnabled = !_audioHapticsBusy;
        SaveAudioHapticsPathButton.IsEnabled = !_audioHapticsBusy;
    }

    private string? PickExecutableWithWin32Dialog(string? currentPath)
    {
        const int maxFileChars = 32768;
        const int OfnReadOnlyHide = 0x00000004;
        const int OfnNoChangeDir = 0x00000008;
        const int OfnPathMustExist = 0x00000800;
        const int OfnFileMustExist = 0x00001000;
        const int OfnExplorer = 0x00080000;

        var filterChars = "可执行文件 (*.exe)\0*.exe\0所有文件 (*.*)\0*.*\0\0".ToCharArray();
        var titleChars = "选择音频转震动驱动可执行文件\0".ToCharArray();

        string? initialDir = null;
        var initialFileName = string.Empty;
        if (!string.IsNullOrWhiteSpace(currentPath))
        {
            try
            {
                var full = Path.GetFullPath(currentPath.Trim());
                var dir = Path.GetDirectoryName(full);
                if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                {
                    initialDir = dir;
                }

                initialFileName = Path.GetFileName(full);
            }
            catch
            {
                // 当前文本框不是合法路径时忽略初始目录。
            }
        }

        var filePtr = IntPtr.Zero;
        var filterPtr = IntPtr.Zero;
        var titlePtr = IntPtr.Zero;
        var initialDirPtr = IntPtr.Zero;

        try
        {
            filePtr = Marshal.AllocHGlobal(maxFileChars * sizeof(char));
            // 缓冲区清零，防止尾部残留未初始化字符。
            var zeroInit = new char[maxFileChars];
            if (!string.IsNullOrEmpty(initialFileName) && initialFileName.Length < maxFileChars - 1)
            {
                initialFileName.CopyTo(0, zeroInit, 0, initialFileName.Length);
            }

            Marshal.Copy(zeroInit, 0, filePtr, maxFileChars);

            filterPtr = Marshal.AllocHGlobal(filterChars.Length * sizeof(char));
            Marshal.Copy(filterChars, 0, filterPtr, filterChars.Length);

            titlePtr = Marshal.AllocHGlobal(titleChars.Length * sizeof(char));
            Marshal.Copy(titleChars, 0, titlePtr, titleChars.Length);

            if (!string.IsNullOrEmpty(initialDir))
            {
                var dirChars = (initialDir + "\0").ToCharArray();
                initialDirPtr = Marshal.AllocHGlobal(dirChars.Length * sizeof(char));
                Marshal.Copy(dirChars, 0, initialDirPtr, dirChars.Length);
            }

            var ofn = new OPENFILENAMEW
            {
                lStructSize = Marshal.SizeOf<OPENFILENAMEW>(),
                hwndOwner = WinRT.Interop.WindowNative.GetWindowHandle(this),
                lpstrFilter = filterPtr,
                nFilterIndex = 1,
                lpstrFile = filePtr,
                nMaxFile = maxFileChars,
                lpstrInitialDir = initialDirPtr,
                lpstrTitle = titlePtr,
                Flags = OfnFileMustExist | OfnPathMustExist | OfnNoChangeDir | OfnExplorer | OfnReadOnlyHide,
            };

            if (GetOpenFileNameW(ref ofn))
            {
                return Marshal.PtrToStringUni(filePtr);
            }

            return null;
        }
        finally
        {
            if (filePtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(filePtr);
            }

            if (filterPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(filterPtr);
            }

            if (titlePtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(titlePtr);
            }

            if (initialDirPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(initialDirPtr);
            }
        }
    }

    // ------------------------------------------------------------------
    // 小工具
    // ------------------------------------------------------------------

    private static string FormatNumber(double value)
    {
        return value.ToString("0.##", CultureInfo.InvariantCulture);
    }

    private static string GetAppVersion()
    {
        var version = typeof(MainWindow).Assembly.GetName().Version;
        return version is null ? "1.4.0" : version.Major + "." + version.Minor + "." + version.Build;
    }

    private static bool CheckIsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private sealed class BindingOption
    {
        public BindingOption(string label, ActionBinding binding)
        {
            Label = label;
            Binding = binding;
        }

        public string Label { get; }

        public ActionBinding Binding { get; }
    }

    private sealed class SlotEditor
    {
        public SlotEditor(ComboBox combo, ControllerButton button, string label)
        {
            Combo = combo;
            Button = button;
            Label = label;
        }

        public ComboBox Combo { get; }

        public ControllerButton Button { get; }

        public string Label { get; }
    }

    private sealed record AutoStartOperationResult(bool LegacyCleaned, string? LegacyCleanupError);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OPENFILENAMEW
    {
        public int lStructSize;
        public IntPtr hwndOwner;
        public IntPtr hInstance;
        public IntPtr lpstrFilter;
        public IntPtr lpstrCustomFilter;
        public int nMaxCustFilter;
        public int nFilterIndex;
        public IntPtr lpstrFile;
        public int nMaxFile;
        public IntPtr lpstrFileTitle;
        public int nMaxFileTitle;
        public IntPtr lpstrInitialDir;
        public IntPtr lpstrTitle;
        public int Flags;
        public short nFileOffset;
        public short nFileExtension;
        public IntPtr lpstrDefExt;
        public IntPtr lCustData;
        public IntPtr lpfnHook;
        public IntPtr lpTemplateName;
        public IntPtr pvReserved;
        public int dwReserved;
        public int FlagsEx;
    }

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetOpenFileNameW(ref OPENFILENAMEW lpofn);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hwnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hwnd);
}

/// <summary>界面底部运行日志的一行（DataTemplate 通过 {Binding Text} 读取）。</summary>
public sealed class LogItem
{
    /// <summary>已带时间戳的整行日志文本。</summary>
    public string Text { get; init; } = string.Empty;
}
