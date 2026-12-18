using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using DeskMouse.App.DaemonBridge;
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
/// WinUI 3 主窗口（零 FFI 薄原生界面壳）：
/// 通过 <see cref="DaemonProcessHost"/>（NDJSON 标准流）与 <see cref="DaemonCliClient"/>（CLI --json）
/// 托管并桥接 Rust 原生核心 <c>desk-daemon.exe</c>。所有界面状态只在 UI 线程读写。
/// </summary>
public sealed partial class MainWindow : Window
{
    private const int MaxLogEntries = 30;
    private const int SwRestore = 9;
    private const string SteamSyncPreviewHint = "预览完成，尚未写入。确认后将写入上方路径。";

    private static readonly (string CanonicalButton, string Action)[] DefaultBaseBindings =
    {
        ("RightShoulder", "MouseButton: Left"),
        ("LeftShoulder", "MouseButton: Right"),
        ("South", "Key: Return"),
        ("East", "Key: Escape"),
        ("West", "Key: RightControl"),
        ("North", "MouseButton: Middle"),
        ("DPadUp", "Key: Up"),
        ("DPadDown", "Key: Down"),
        ("DPadLeft", "Key: Left"),
        ("DPadRight", "Key: Right"),
        ("RightTrackpadClick", "MouseButton: Left"),
        ("View", "SystemAction: ToggleTouchKeyboard"),
    };

    private static readonly (string CanonicalButton, string Action)[] DefaultLeftLayerBindings =
    {
        ("East", "Key: Backspace"),
        ("South", "Key: Space"),
        ("North", "KeyCombo: LeftAlt+Tab"),
    };

    private static readonly Dictionary<string, string> ButtonAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["A"] = "South",
        ["B"] = "East",
        ["X"] = "West",
        ["Y"] = "North",
        ["L1"] = "LeftShoulder",
        ["R1"] = "RightShoulder",
        ["L2Click"] = "LeftTriggerClick",
        ["R2Click"] = "RightTriggerClick",
    };

    private static readonly BindingOption[] BindingOptionList =
    {
        new("鼠标左键", "MouseButton: Left"),
        new("鼠标右键", "MouseButton: Right"),
        new("鼠标中键", "MouseButton: Middle"),
        new("Enter", "Key: Return"),
        new("Esc", "Key: Escape"),
        new("右 Ctrl", "Key: RightControl"),
        new("右 Alt", "Key: RightAlt"),
        new("方向键 上", "Key: Up"),
        new("方向键 下", "Key: Down"),
        new("方向键 左", "Key: Left"),
        new("方向键 右", "Key: Right"),
        new("Backspace（删除）", "Key: Backspace"),
        new("Space（空格）", "Key: Space"),
        new("Tab", "Key: Tab"),
        new("切换窗口（Alt+Tab）", "KeyCombo: LeftAlt+Tab"),
        new("任务视图（Win+Tab）", "KeyCombo: LeftWindows+Tab"),
        new("关闭标签（Ctrl+W）", "KeyCombo: LeftControl+W"),
        new("复制（Ctrl+C）", "KeyCombo: LeftControl+C"),
        new("粘贴（Ctrl+V）", "KeyCombo: LeftControl+V"),
        new("撤销（Ctrl+Z）", "KeyCombo: LeftControl+Z"),
        new("音量+", "Key: VolumeUp"),
        new("音量-", "Key: VolumeDown"),
        new("播放暂停", "Key: MediaPlayPause"),
        new("切换触摸键盘（SystemAction: ToggleTouchKeyboard）", "SystemAction: ToggleTouchKeyboard"),
        new("未绑定", "None"),
    };

    private readonly DispatcherQueue _dispatcherQueue;
    private readonly DaemonProcessHost _daemonHost;
    private readonly DaemonCliClient _cliClient;
    private readonly SemaphoreSlim _configOpLock = new(1, 1);
    private readonly bool _isAdministrator;
    private readonly ObservableCollection<LogItem> _logItems = new();
    private readonly DispatcherTimer _saveTimer;
    private readonly DispatcherTimer _configPollTimer;

    private SlotEditor[] _slots = Array.Empty<SlotEditor>();
    private SlotEditor[] _leftLayerSlots = Array.Empty<SlotEditor>();
    private TrayIconManager? _tray;
    private string _configPath;
    private DaemonAppConfig _uiConfig = DaemonAppConfig.CreateDefaultPlaceholder();
    private string? _configSignature;
    private DaemonRuntimeStatus? _latestStatus;
    private DaemonAudioHapticsStatusResponse? _latestAudioHapticsStatus;

    private DaemonRuntimeState? _lastLoggedState;
    private string _lastLoggedMessage = string.Empty;
    private string _lastLoggedController = string.Empty;
    private DaemonInputBackendKind? _lastLoggedBackend;
    private string? _lastLoggedFallbackReason;

    // 构造期间（InitializeComponent 会触发若干控件事件）先屏蔽事件，界面初始化完再放开。
    private bool _suppressConfigEvents = true;
    private bool _mouseSensitivityDirty;
    private bool _mouseDeadzoneDirty;
    private bool _scrollSensitivityDirty;
    private bool _exiting;
    private bool _coreCleanedUp;
    private bool _allCleanedUp;
    private bool _syncBusy;
    private bool _autoStartOperationInProgress;
    private DaemonSteamTemplateMode _pendingSyncMode = DaemonSteamTemplateMode.Mapped;
    private bool? _steamLayoutIsBlank;
    private bool _blankLayoutCheckRunning;
    private bool _blankLayoutCheckQueued;
    private bool _audioHapticsBusy;
    private bool _audioHapticsRefreshRunning;
    private int _pollTickCounter;

    private bool _userPaused;
    private bool _pausedByPowerSuspend;
    private bool _manualYieldActive;

    public MainWindow()
    {
        InitializeComponent();

        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
        _isAdministrator = CheckIsAdministrator();
        _configPath = GetDefaultConfigPath();

        _daemonHost = new DaemonProcessHost();
        _cliClient = new DaemonCliClient(_daemonHost);

        _daemonHost.ReadyReceived += OnDaemonReadyReceived;
        _daemonHost.StatusReceived += OnDaemonStatusReceived;
        _daemonHost.RadialEventReceived += OnDaemonRadialEventReceived;
        _daemonHost.LogReceived += OnDaemonLogReceived;
        _daemonHost.ProcessExited += OnDaemonProcessExited;

        InitializeWindowChrome();

        LogList.ItemsSource = _logItems;
        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(380) };
        _saveTimer.Tick += SaveDebounceTimer_Tick;
        _configPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _configPollTimer.Tick += ConfigPollTimer_Tick;

        InitializeSlotEditors();
        ApplyConfigToUi(_uiConfig);

        AutoStartSwitch.IsOn = _uiConfig.AutoStart;
        PermissionText.Text = _isAdministrator ? "管理员（可穿透 UIPI）" : "标准用户（可能受 UIPI 拦截）";
        DaemonPidText.Text = "守护核心：启动中…";
        ConfigPathText.Text = _configPath;
        VersionText.Text = "Rust 原生核心 · v" + GetAppVersion();

        _suppressConfigEvents = false;

        AppendLog("WinUI 3 薄界面壳已启动（v" + GetAppVersion() + "）。");

        try
        {
            _daemonHost.Start();
            var pid = _daemonHost.CurrentPid;
            if (pid is int p)
            {
                DaemonPidText.Text = $"守护核心 PID {p}（连接中…）";
                AppendLog($"已拉起原生守护核心 desk-daemon.exe（PID {p}）。");
            }
        }
        catch (Exception ex)
        {
            DaemonPidText.Text = "守护核心：启动失败";
            AppendLog("启动原生守护核心失败：" + ex.Message);
            ShowNotice(InfoBarSeverity.Error, "守护核心启动失败", ex.Message);
            var failed = new DaemonRuntimeStatus
            {
                Pid = 0,
                State = DaemonRuntimeState.Error,
                SteamState = DaemonSteamState.NoSteam,
                ControllerName = string.Empty,
                ConfigPath = _configPath,
                BindingsCount = _uiConfig.CountEffectiveBindings(),
                InputBackend = DaemonInputBackendKind.Win32SendInput,
                LastMessage = "启动 desk-daemon.exe 失败：" + ex.Message,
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
                togglePauseRequested: () => _dispatcherQueue.TryEnqueue(() => _ = TogglePauseAsync()),
                toggleNaturalScrollRequested: () => _dispatcherQueue.TryEnqueue(() => _ = ToggleNaturalScrollFromTrayAsync()),
                toggleTrackpadHapticsRequested: () => _dispatcherQueue.TryEnqueue(() => _ = ToggleTrackpadHapticsFromTrayAsync()),
                syncRequested: () => _dispatcherQueue.TryEnqueue(() => _ = SyncFromTrayAsync()),
                exitRequested: () => _dispatcherQueue.TryEnqueue(() => _ = RequestExitAsync()),
                isPaused: IsPausedForTray,
                isNaturalScrollEnabled: () => _uiConfig.InvertVerticalScroll,
                isTrackpadHapticsEnabled: () => _uiConfig.TrackpadHapticsEnabled,
                toggleAudioHapticsRequested: () => _dispatcherQueue.TryEnqueue(() => _ = ToggleAudioHapticsFromTrayAsync()),
                isAudioHapticsRunning: () => _latestAudioHapticsStatus?.IsRunning ?? false,
                powerSuspend: () => _dispatcherQueue.TryEnqueue(() => _ = HandlePowerSuspendAsync()),
                powerResume: () => _dispatcherQueue.TryEnqueue(() => _ = HandlePowerResumeAsync()),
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

        _ = InitializeAsync();
    }

    private async Task InitializeAsync()
    {
        try
        {
            await _configOpLock.WaitAsync();
            try
            {
                var resolvedPath = await _cliClient.GetConfigPathAsync();
                if (!_exiting && !string.IsNullOrWhiteSpace(resolvedPath))
                {
                    _configPath = resolvedPath;
                    ConfigPathText.Text = _configPath;
                }

                var loaded = await _cliClient.GetConfigAsync();
                if (_exiting)
                {
                    return;
                }

                _uiConfig = loaded;
                _configSignature = TryGetConfigSignature();
                ApplyConfigToUi(_uiConfig);
                AppendLog("配置已通过 CLI 加载：" + _uiConfig.CountEffectiveBindings() + " 个有效绑定；" + _configPath);
            }
            finally
            {
                _configOpLock.Release();
            }
        }
        catch (Exception ex)
        {
            if (!_exiting)
            {
                AppendLog("加载配置失败：" + ex.Message);
                ShowNotice(InfoBarSeverity.Warning, "加载配置失败", ex.Message);
            }
        }

        if (_exiting)
        {
            return;
        }

        await Task.WhenAll(
            InitializeAutoStartStateAsync(),
            RefreshBlankLayoutHintAsync(),
            RefreshAudioHapticsStatusAsync());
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
            SystemBackdrop = new MicaBackdrop();
        }
        catch
        {
            // 不支持的旧系统或远程桌面会进入 catch。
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

    /// <summary>托盘菜单「退出程序」：优雅通知守护进程释放全部按键与手柄后退出。</summary>
    private async Task RequestExitAsync()
    {
        if (_exiting)
        {
            return;
        }

        _exiting = true;
        try
        {
            AppendLog("正在退出程序：通知守护核心释放全部按键与手柄…");
        }
        catch
        {
            // 忽略日志异常。
        }

        StopTimers();
        try
        {
            await _daemonHost.ShutdownGracefullyAsync();
        }
        catch (Exception ex)
        {
            Program.WriteEarlyLog("优雅关闭守护进程失败：" + ex.Message);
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

    /// <summary>WM_ENDSESSION：在系统关机 / 注销时同步关闭守护进程并释放全部输入与手柄句柄。</summary>
    private void HandleSystemShutdown()
    {
        if (_exiting)
        {
            return;
        }

        _exiting = true;
        try
        {
            AppendLog("系统即将关机：立即通知守护核心释放全部按键与手柄。");
        }
        catch
        {
            // 忽略日志异常。
        }

        CleanupCore();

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

    private void StopTimers()
    {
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
    }

    private void CleanupCore()
    {
        if (_coreCleanedUp)
        {
            return;
        }

        _coreCleanedUp = true;
        StopTimers();

        try
        {
            _daemonHost.ReadyReceived -= OnDaemonReadyReceived;
            _daemonHost.StatusReceived -= OnDaemonStatusReceived;
            _daemonHost.RadialEventReceived -= OnDaemonRadialEventReceived;
            _daemonHost.LogReceived -= OnDaemonLogReceived;
            _daemonHost.ProcessExited -= OnDaemonProcessExited;
        }
        catch
        {
            // 忽略。
        }

        try
        {
            _daemonHost.Dispose();
        }
        catch (Exception ex)
        {
            Program.WriteEarlyLog("停止守护进程失败：" + ex.Message);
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

    private async Task HandlePowerSuspendAsync()
    {
        if (_exiting || _pausedByPowerSuspend)
        {
            return;
        }

        _pausedByPowerSuspend = true;
        if (!IsPausedForTray())
        {
            await _daemonHost.SendPauseAsync();
            AppendLog("系统休眠：已通知守护核心暂停注入并释放按键。");
        }
    }

    private async Task HandlePowerResumeAsync()
    {
        if (_exiting)
        {
            return;
        }

        var wasSuspended = _pausedByPowerSuspend;
        _pausedByPowerSuspend = false;

        if (wasSuspended && !_userPaused)
        {
            await _daemonHost.SendResumeAsync();
            AppendLog("系统唤醒：已恢复接管。");
        }

        await _daemonHost.SendReloadAsync();
    }

    // ------------------------------------------------------------------
    // 配置与界面（CLI + 热重载双向感知）
    // ------------------------------------------------------------------

    private void InitializeSlotEditors()
    {
        _slots = new[]
        {
            new SlotEditor(R1Combo, "RightShoulder", "R1 右肩键"),
            new SlotEditor(L1Combo, "LeftShoulder", "L1 左肩键"),
            new SlotEditor(ACombo, "South", "A 确认"),
            new SlotEditor(BCombo, "East", "B 返回"),
            new SlotEditor(XCombo, "West", "X 语音唤醒"),
            new SlotEditor(YCombo, "North", "Y 鼠标中键"),
            new SlotEditor(DPadUpCombo, "DPadUp", "十字键 上"),
            new SlotEditor(DPadDownCombo, "DPadDown", "十字键 下"),
            new SlotEditor(DPadLeftCombo, "DPadLeft", "十字键 左"),
            new SlotEditor(DPadRightCombo, "DPadRight", "十字键 右"),
            new SlotEditor(L4Combo, "L4", "L4 左背键上"),
            new SlotEditor(L5Combo, "L5", "L5 左背键下"),
            new SlotEditor(R4Combo, "R4", "R4 右背键上"),
            new SlotEditor(R5Combo, "R5", "R5 右背键下"),
            new SlotEditor(RightTrackpadClickCombo, "RightTrackpadClick", "右触控板按压"),
            new SlotEditor(LeftTrackpadClickCombo, "LeftTrackpadClick", "左触控板按压"),
        };

        _leftLayerSlots = new[]
        {
            new SlotEditor(LtACombo, "South", "LT + A"),
            new SlotEditor(LtBCombo, "East", "LT + B"),
            new SlotEditor(LtXCombo, "West", "LT + X"),
            new SlotEditor(LtYCombo, "North", "LT + Y"),
            new SlotEditor(LtDPadUpCombo, "DPadUp", "LT + 十字键 上"),
            new SlotEditor(LtDPadDownCombo, "DPadDown", "LT + 十字键 下"),
            new SlotEditor(LtDPadLeftCombo, "DPadLeft", "LT + 十字键 左"),
            new SlotEditor(LtDPadRightCombo, "DPadRight", "LT + 十字键 右"),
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
                slot.Combo.Items.Add(new ComboBoxItem { Content = option.Label, Tag = option.Action });
            }
        }
    }

    private static void PopulateBindingCombo(SlotEditor slot, string currentAction)
    {
        var normalizedCurrent = NormalizeActionForMatch(currentAction);
        var combo = slot.Combo;
        combo.Items.Clear();
        var selectedIndex = -1;
        for (var i = 0; i < BindingOptionList.Length; i++)
        {
            var option = BindingOptionList[i];
            combo.Items.Add(new ComboBoxItem { Content = option.Label, Tag = option.Action });
            if (string.Equals(NormalizeActionForMatch(option.Action), normalizedCurrent, StringComparison.OrdinalIgnoreCase))
            {
                selectedIndex = i;
            }
        }

        if (selectedIndex < 0)
        {
            // 外部 Agent 写入的内置列表之外的合法动作也要如实显示，绝不强行改成默认值。
            combo.Items.Add(new ComboBoxItem { Content = "自定义：" + currentAction, Tag = currentAction });
            selectedIndex = combo.Items.Count - 1;
        }

        combo.SelectedIndex = selectedIndex;
    }

    private static string ResolveCanonicalButton(string key)
    {
        var trimmed = key.Trim();
        return ButtonAliases.TryGetValue(trimmed, out var canonical) ? canonical : trimmed;
    }

    private static string GetBindingFromMap(
        IReadOnlyDictionary<string, string>? bindings,
        string canonicalButton)
    {
        if (bindings is null)
        {
            return "None";
        }

        foreach (var pair in bindings)
        {
            if (string.Equals(ResolveCanonicalButton(pair.Key), canonicalButton, StringComparison.OrdinalIgnoreCase))
            {
                return string.IsNullOrWhiteSpace(pair.Value) ? "None" : pair.Value.Trim();
            }
        }

        return "None";
    }

    private static string NormalizeActionForMatch(string? action)
    {
        if (DaemonAppConfig.IsNoneAction(action))
        {
            return "None";
        }

        var trimmed = action!.Trim();
        var colon = trimmed.IndexOf(':');
        if (colon > 0 && colon < trimmed.Length - 1)
        {
            var kind = trimmed[..colon].Trim();
            var val = trimmed[(colon + 1)..].Trim();
            if (string.Equals(kind, "KeyCombo", StringComparison.OrdinalIgnoreCase))
            {
                val = string.Join("+", val.Split('+').Select(p => p.Trim()));
            }

            return $"{kind}: {val}";
        }

        return trimmed;
    }

    private static string FormatBindingLabel(string action)
    {
        var normalized = NormalizeActionForMatch(action);
        foreach (var option in BindingOptionList)
        {
            if (string.Equals(NormalizeActionForMatch(option.Action), normalized, StringComparison.OrdinalIgnoreCase))
            {
                return option.Label;
            }
        }

        return DaemonAppConfig.IsNoneAction(action) ? "未绑定" : action;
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

    private void ApplyConfigToUi(DaemonAppConfig config)
    {
        var previousSuppress = _suppressConfigEvents;
        _suppressConfigEvents = true;
        try
        {
            _mouseSensitivityDirty = false;
            _mouseDeadzoneDirty = false;
            _scrollSensitivityDirty = false;

            MouseSensitivitySlider.Value = Math.Clamp(
                config.MouseSensitivity, MouseSensitivitySlider.Minimum, MouseSensitivitySlider.Maximum);
            MouseSensitivityValueText.Text = FormatNumber(config.MouseSensitivity);

            MouseDeadzoneSlider.Value = Math.Clamp(
                config.MouseDeadzone, MouseDeadzoneSlider.Minimum, MouseDeadzoneSlider.Maximum);
            MouseDeadzoneValueText.Text = FormatDeadzone(config.MouseDeadzone);

            ScrollSensitivitySlider.Value = Math.Clamp(
                config.ScrollSensitivity, ScrollSensitivitySlider.Minimum, ScrollSensitivitySlider.Maximum);
            ScrollSensitivityValueText.Text = FormatNumber(config.ScrollSensitivity);

            InvertVerticalCheckBox.IsChecked = config.InvertVerticalScroll;
            InvertHorizontalCheckBox.IsChecked = config.InvertHorizontalScroll;

            TrackpadHapticsSwitch.IsOn = config.TrackpadHapticsEnabled;
            TrackpadHapticsStrengthCombo.SelectedIndex = config.TrackpadHapticsStrength switch
            {
                DaemonTrackpadHapticStrength.Low => 0,
                DaemonTrackpadHapticStrength.High => 2,
                _ => 1,
            };
            TrackpadHapticsStrengthCombo.IsEnabled = config.TrackpadHapticsEnabled;

            SteamModeCombo.SelectedIndex = config.SteamCoexistenceMode switch
            {
                DaemonSteamCoexistenceMode.OffOnlyInGame => 1,
                DaemonSteamCoexistenceMode.Manual => 2,
                _ => 0,
            };
            UpdateManualYieldButtonVisibility();

            foreach (var slot in _slots)
            {
                PopulateBindingCombo(slot, GetBindingFromMap(config.Bindings, slot.CanonicalButton));
            }

            var leftLayer = config.LeftTriggerHold ?? new DaemonTriggerHoldLayerConfig();
            LeftTriggerHoldSwitch.IsOn = leftLayer.Enabled;
            foreach (var slot in _leftLayerSlots)
            {
                PopulateBindingCombo(slot, GetBindingFromMap(leftLayer.Bindings, slot.CanonicalButton));
            }

            var audioHaptics = config.AudioHaptics ?? new DaemonAudioHapticsConfig();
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

    private void UpdateManualYieldButtonVisibility()
    {
        var isManual = _uiConfig.SteamCoexistenceMode == DaemonSteamCoexistenceMode.Manual;
        ManualYieldButton.Visibility = isManual ? Visibility.Visible : Visibility.Collapsed;
        ManualYieldButton.Content = _manualYieldActive ? "结束礼让" : "手动礼让";
    }

    private string? TryGetConfigSignature()
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_configPath) || !File.Exists(_configPath))
            {
                return null;
            }

            var info = new FileInfo(_configPath);
            return $"{info.Length}:{info.LastWriteTimeUtc.Ticks}";
        }
        catch
        {
            return null;
        }
    }

    private void ConfigPollTimer_Tick(object? sender, object e)
    {
        if (_exiting)
        {
            return;
        }

        _ = RefreshFromExternalConfigIfChangedAsync();

        _pollTickCounter++;
        // 窗口可见时每次刷新音频转震动状态；最小化到托盘时每 3 次（约 4.5s）刷新一次以保持托盘菜单勾选准确。
        if (AppWindow.IsVisible || _pollTickCounter % 3 == 0)
        {
            _ = RefreshAudioHapticsStatusAsync();
        }
    }

    /// <summary>
    /// 外部 Agent / CLI 改写 config.json 后：通过 CLI 重新读取配置并刷新界面，
    /// 同时通知守护核心热重载。刷新过程中用 _suppressConfigEvents 屏蔽控件事件，绝不覆盖外部修改。
    /// </summary>
    private async Task RefreshFromExternalConfigIfChangedAsync()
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

        if (!await _configOpLock.WaitAsync(0))
        {
            // 正在执行内部配置写入，稍后再检。
            return;
        }

        try
        {
            var latestSig = TryGetConfigSignature();
            if (string.Equals(latestSig ?? string.Empty, _configSignature ?? string.Empty, StringComparison.Ordinal))
            {
                return;
            }

            _saveTimer.Stop();
            var loaded = await _cliClient.GetConfigAsync();
            if (_exiting)
            {
                return;
            }

            _uiConfig = loaded;
            _uiConfig.AutoStart = AutoStartSwitch.IsOn;
            _configSignature = TryGetConfigSignature();
            ApplyConfigToUi(_uiConfig);
            await _daemonHost.SendReloadAsync();

            AppendLog("检测到外部配置修改，界面已刷新并热重载守护核心。");
            _ = RefreshBlankLayoutHintAsync();
            _ = RefreshAudioHapticsStatusAsync();
        }
        catch (Exception ex)
        {
            if (!_exiting)
            {
                AppendLog("读取外部配置失败（稍后重试）：" + ex.Message);
            }
        }
        finally
        {
            _configOpLock.Release();
        }
    }

    private void ScheduleDebouncedSave()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private async void SaveDebounceTimer_Tick(object? sender, object e)
    {
        _saveTimer.Stop();
        if (_suppressConfigEvents || (!_mouseSensitivityDirty && !_mouseDeadzoneDirty && !_scrollSensitivityDirty))
        {
            return;
        }

        var changes = new List<(string Key, string Value)>();
        if (_mouseSensitivityDirty)
        {
            changes.Add(("mouseSensitivity", FormatNumber(MouseSensitivitySlider.Value)));
        }

        if (_mouseDeadzoneDirty)
        {
            changes.Add(("mouseDeadzone", FormatDeadzone(MouseDeadzoneSlider.Value)));
        }

        if (_scrollSensitivityDirty)
        {
            changes.Add(("scrollSensitivity", FormatNumber(ScrollSensitivitySlider.Value)));
        }

        _mouseSensitivityDirty = false;
        _mouseDeadzoneDirty = false;
        _scrollSensitivityDirty = false;

        await SaveConfigFieldsAsync(
            changes,
            $"灵敏度与死区参数已保存并热重载（鼠标灵敏度 {FormatNumber(MouseSensitivitySlider.Value)}，死区 {FormatDeadzone(MouseDeadzoneSlider.Value)}，滚轮灵敏度 {FormatNumber(ScrollSensitivitySlider.Value)}）。");
    }

    private async Task<bool> SaveConfigFieldsAsync(
        IReadOnlyList<(string Key, string Value)> changes,
        string successLogMessage,
        bool notifyReload = true)
    {
        if (_exiting || changes.Count == 0)
        {
            return false;
        }

        await _configOpLock.WaitAsync();
        try
        {
            if (await AbortIfExternalConfigChangedLockedAsync())
            {
                return false;
            }

            DaemonConfigMutationResponse? lastResp = null;
            for (var i = 0; i < changes.Count; i++)
            {
                var (key, value) = changes[i];
                var reloadThisStep = notifyReload && i == changes.Count - 1;
                lastResp = await _cliClient.SetConfigAsync(key, value, notifyReload: reloadThisStep);
            }

            if (lastResp?.Config is not null)
            {
                _uiConfig = lastResp.Config;
                if (!string.IsNullOrWhiteSpace(lastResp.ConfigPath))
                {
                    _configPath = lastResp.ConfigPath;
                    ConfigPathText.Text = _configPath;
                }
            }

            _configSignature = TryGetConfigSignature();
            UpdateBindingCountText();
            AppendLog(successLogMessage);
            return true;
        }
        catch (Exception ex)
        {
            AppendLog("保存配置失败：" + ex.Message);
            ShowNotice(InfoBarSeverity.Error, "保存配置失败", ex.Message);
            ApplyConfigToUi(_uiConfig);
            return false;
        }
        finally
        {
            _configOpLock.Release();
        }
    }

    private async Task<bool> SaveButtonBindingAsync(
        string button,
        string action,
        string? layer,
        string successLogMessage)
    {
        if (_exiting)
        {
            return false;
        }

        await _configOpLock.WaitAsync();
        try
        {
            if (await AbortIfExternalConfigChangedLockedAsync())
            {
                return false;
            }

            var resp = await _cliClient.BindButtonAsync(button, action, layer, notifyReload: true);
            if (resp.Config is not null)
            {
                _uiConfig = resp.Config;
            }

            _configSignature = TryGetConfigSignature();
            UpdateBindingCountText();
            AppendLog(successLogMessage);
            return true;
        }
        catch (Exception ex)
        {
            AppendLog("保存按键绑定失败：" + ex.Message);
            ShowNotice(InfoBarSeverity.Error, "保存按键绑定失败", ex.Message);
            ApplyConfigToUi(_uiConfig);
            return false;
        }
        finally
        {
            _configOpLock.Release();
        }
    }

    private async Task<bool> AbortIfExternalConfigChangedLockedAsync()
    {
        var diskSignature = TryGetConfigSignature();
        if (string.Equals(diskSignature ?? string.Empty, _configSignature ?? string.Empty, StringComparison.Ordinal))
        {
            return false;
        }

        AppendLog("检测到配置文件已被外部修改，已放弃本次界面改动并载入磁盘上的新配置。");
        try
        {
            var loaded = await _cliClient.GetConfigAsync();
            _uiConfig = loaded;
            _uiConfig.AutoStart = AutoStartSwitch.IsOn;
            _configSignature = TryGetConfigSignature();
            ApplyConfigToUi(_uiConfig);
            await _daemonHost.SendReloadAsync();
        }
        catch (Exception ex)
        {
            AppendLog("载入外部配置失败：" + ex.Message);
        }

        return true;
    }

    private void MouseSensitivitySlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressConfigEvents)
        {
            return;
        }

        MouseSensitivityValueText.Text = FormatNumber(e.NewValue);
        _mouseSensitivityDirty = true;
        ScheduleDebouncedSave();
    }

    private void MouseDeadzoneSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressConfigEvents)
        {
            return;
        }

        MouseDeadzoneValueText.Text = FormatDeadzone(e.NewValue);
        _mouseDeadzoneDirty = true;
        ScheduleDebouncedSave();
    }

    private void ScrollSensitivitySlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressConfigEvents)
        {
            return;
        }

        ScrollSensitivityValueText.Text = FormatNumber(e.NewValue);
        _scrollSensitivityDirty = true;
        ScheduleDebouncedSave();
    }

    private async void InvertCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressConfigEvents)
        {
            return;
        }

        var vertical = InvertVerticalCheckBox.IsChecked == true;
        var horizontal = InvertHorizontalCheckBox.IsChecked == true;
        await SaveConfigFieldsAsync(
            new[]
            {
                ("invertVerticalScroll", vertical ? "true" : "false"),
                ("invertHorizontalScroll", horizontal ? "true" : "false"),
            },
            "滚轮反转设置已保存并热重载。");
    }

    private static string FormatHapticStrength(DaemonTrackpadHapticStrength strength)
    {
        return strength switch
        {
            DaemonTrackpadHapticStrength.Low => "轻柔",
            DaemonTrackpadHapticStrength.High => "明显",
            _ => "适中",
        };
    }

    private async void TrackpadHapticsSwitch_Toggled(object sender, RoutedEventArgs e)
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

        var saved = await SaveConfigFieldsAsync(
            new[] { ("trackpadHapticsEnabled", enabled ? "true" : "false") },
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

    private async void TrackpadHapticsStrengthCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressConfigEvents)
        {
            return;
        }

        var strength = TrackpadHapticsStrengthCombo.SelectedIndex switch
        {
            0 => DaemonTrackpadHapticStrength.Low,
            2 => DaemonTrackpadHapticStrength.High,
            _ => DaemonTrackpadHapticStrength.Medium,
        };
        if (strength == _uiConfig.TrackpadHapticsStrength)
        {
            return;
        }

        await SaveConfigFieldsAsync(
            new[] { ("trackpadHapticsStrength", strength.ToString()) },
            "触控板震动强度已切换为：" + FormatHapticStrength(strength) + "，已保存并热重载。");
    }

    /// <summary>托盘菜单「左触控板自然滚动（反转垂直）」：一键切换 InvertVerticalScroll 并保存 + 热重载。</summary>
    private async Task ToggleNaturalScrollFromTrayAsync()
    {
        if (_exiting)
        {
            return;
        }

        var enabled = !_uiConfig.InvertVerticalScroll;
        var saved = await SaveConfigFieldsAsync(
            new[] { ("invertVerticalScroll", enabled ? "true" : "false") },
            enabled
                ? "托盘：已开启左触控板自然滚动（反转垂直滚轮），已保存并热重载。"
                : "托盘：已关闭左触控板自然滚动（恢复默认垂直滚轮方向），已保存并热重载。");
        if (saved)
        {
            ApplyConfigToUi(_uiConfig);
        }
    }

    /// <summary>托盘菜单「触控板震动反馈」：一键开关 TrackpadHapticsEnabled 并保存 + 热重载。</summary>
    private async Task ToggleTrackpadHapticsFromTrayAsync()
    {
        if (_exiting)
        {
            return;
        }

        var enabled = !_uiConfig.TrackpadHapticsEnabled;
        var saved = await SaveConfigFieldsAsync(
            new[] { ("trackpadHapticsEnabled", enabled ? "true" : "false") },
            enabled
                ? "托盘：已开启触控板震动反馈，已保存并热重载。"
                : "托盘：已关闭触控板震动反馈，已保存并热重载。");
        if (saved)
        {
            ApplyConfigToUi(_uiConfig);
        }
    }

    private async void SteamModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressConfigEvents)
        {
            return;
        }

        var mode = SteamModeCombo.SelectedIndex switch
        {
            1 => DaemonSteamCoexistenceMode.OffOnlyInGame,
            2 => DaemonSteamCoexistenceMode.Manual,
            _ => DaemonSteamCoexistenceMode.OffWhileSteam,
        };

        if (mode == _uiConfig.SteamCoexistenceMode)
        {
            return;
        }

        var saved = await SaveConfigFieldsAsync(
            new[] { ("steamCoexistenceMode", mode.ToString()) },
            mode switch
            {
                DaemonSteamCoexistenceMode.Manual => "Steam 共存策略已切换为：仅手动切换。",
                DaemonSteamCoexistenceMode.OffOnlyInGame => "Steam 共存策略已切换为：仅游戏时礼让（推荐配 Steam 桌面清零）。",
                _ => "Steam 共存策略已切换为：打开 Steam 时自动礼让。",
            });
        if (saved)
        {
            if (mode != DaemonSteamCoexistenceMode.Manual && _manualYieldActive)
            {
                _manualYieldActive = false;
                await _daemonHost.SendYieldAsync(false);
            }

            UpdateManualYieldButtonVisibility();
            UpdateBlankLayoutHintBar();
            if (mode == DaemonSteamCoexistenceMode.OffOnlyInGame)
            {
                _ = RefreshBlankLayoutHintAsync();
            }
        }
    }

    private async void BindingCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox combo)
        {
            await HandleSlotComboSelectionChangedAsync(combo, isLeftTriggerLayer: false);
        }
    }

    private async void LeftLayerBindingCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox combo)
        {
            await HandleSlotComboSelectionChangedAsync(combo, isLeftTriggerLayer: true);
        }
    }

    private async Task HandleSlotComboSelectionChangedAsync(ComboBox combo, bool isLeftTriggerLayer)
    {
        if (_suppressConfigEvents)
        {
            return;
        }

        var slot = FindSlotByCombo(isLeftTriggerLayer ? _leftLayerSlots : _slots, combo);
        if (slot is null || combo.SelectedItem is not ComboBoxItem item || item.Tag is not string selectedAction)
        {
            return;
        }

        var currentMap = isLeftTriggerLayer
            ? _uiConfig.LeftTriggerHold?.Bindings
            : _uiConfig.Bindings;
        var currentAction = GetBindingFromMap(currentMap, slot.CanonicalButton);
        if (string.Equals(
                NormalizeActionForMatch(currentAction),
                NormalizeActionForMatch(selectedAction),
                StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var logPrefix = isLeftTriggerLayer ? "LT 组合键已更新：" : "键位已更新：";
        var saved = await SaveButtonBindingAsync(
            slot.CanonicalButton,
            selectedAction,
            isLeftTriggerLayer ? "leftTrigger" : null,
            logPrefix + slot.Label + " → " + FormatBindingLabel(selectedAction) + "，已热重载。");

        if (saved)
        {
            _dispatcherQueue.TryEnqueue(() =>
            {
                if (!_exiting)
                {
                    ApplyConfigToUi(_uiConfig);
                }
            });
        }
    }

    private async void LeftTriggerHoldSwitch_Toggled(object sender, RoutedEventArgs e)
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

        var saved = await SaveConfigFieldsAsync(
            new[] { ("leftTriggerHold.enabled", enabled ? "true" : "false") },
            enabled ? "左扳机（LT）组合键层已开启并热重载。" : "左扳机（LT）组合键层已关闭并热重载。");
        if (!saved)
        {
            ApplyConfigToUi(_uiConfig);
        }
    }

    private async void ResetLeftLayerButton_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressConfigEvents || _exiting)
        {
            return;
        }

        await _configOpLock.WaitAsync();
        try
        {
            if (await AbortIfExternalConfigChangedLockedAsync())
            {
                return;
            }

            if (_uiConfig.LeftTriggerHold?.Enabled != true)
            {
                await _cliClient.SetConfigAsync("leftTriggerHold.enabled", "true", notifyReload: false);
            }

            var currentBindings = _uiConfig.LeftTriggerHold?.Bindings ?? new Dictionary<string, string>();
            var defaultSet = new HashSet<string>(
                DefaultLeftLayerBindings.Select(x => x.CanonicalButton),
                StringComparer.OrdinalIgnoreCase);

            foreach (var pair in currentBindings)
            {
                var canonical = ResolveCanonicalButton(pair.Key);
                if (!defaultSet.Contains(canonical) && !DaemonAppConfig.IsNoneAction(pair.Value))
                {
                    await _cliClient.BindButtonAsync(canonical, "None", layer: "leftTrigger", notifyReload: false);
                }
            }

            foreach (var (button, action) in DefaultLeftLayerBindings)
            {
                var current = GetBindingFromMap(currentBindings, button);
                if (!string.Equals(NormalizeActionForMatch(current), action, StringComparison.OrdinalIgnoreCase))
                {
                    await _cliClient.BindButtonAsync(button, action, layer: "leftTrigger", notifyReload: false);
                }
            }

            _uiConfig = await _cliClient.GetConfigAsync();
            _configSignature = TryGetConfigSignature();
            await _daemonHost.SendReloadAsync();
            ApplyConfigToUi(_uiConfig);
            AppendLog("已恢复默认 LT 组合键（开启 LT 层，LT+B=Backspace、LT+A=Space、LT+Y=Alt+Tab）并热重载。");
        }
        catch (Exception ex)
        {
            AppendLog("恢复默认 LT 组合键失败：" + ex.Message);
            ShowNotice(InfoBarSeverity.Error, "恢复默认 LT 组合键失败", ex.Message);
            ApplyConfigToUi(_uiConfig);
        }
        finally
        {
            _configOpLock.Release();
        }
    }

    private async void ResetBindingsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressConfigEvents || _exiting)
        {
            return;
        }

        await _configOpLock.WaitAsync();
        try
        {
            if (await AbortIfExternalConfigChangedLockedAsync())
            {
                return;
            }

            var currentBindings = _uiConfig.Bindings ?? new Dictionary<string, string>();
            var defaultSet = new HashSet<string>(
                DefaultBaseBindings.Select(x => x.CanonicalButton),
                StringComparer.OrdinalIgnoreCase);

            foreach (var pair in currentBindings)
            {
                var canonical = ResolveCanonicalButton(pair.Key);
                if (!defaultSet.Contains(canonical) && !DaemonAppConfig.IsNoneAction(pair.Value))
                {
                    await _cliClient.BindButtonAsync(canonical, "None", layer: null, notifyReload: false);
                }
            }

            foreach (var (button, action) in DefaultBaseBindings)
            {
                var current = GetBindingFromMap(currentBindings, button);
                if (!string.Equals(NormalizeActionForMatch(current), action, StringComparison.OrdinalIgnoreCase))
                {
                    await _cliClient.BindButtonAsync(button, action, layer: null, notifyReload: false);
                }
            }

            _uiConfig = await _cliClient.GetConfigAsync();
            _configSignature = TryGetConfigSignature();
            await _daemonHost.SendReloadAsync();
            ApplyConfigToUi(_uiConfig);
            AppendLog("已恢复默认的 12 个键位（含右触摸板按压与 View 触摸键盘）并热重载。");
        }
        catch (Exception ex)
        {
            AppendLog("恢复默认键位失败：" + ex.Message);
            ShowNotice(InfoBarSeverity.Error, "恢复默认键位失败", ex.Message);
            ApplyConfigToUi(_uiConfig);
        }
        finally
        {
            _configOpLock.Release();
        }
    }

    private async void ReloadButton_Click(object sender, RoutedEventArgs e)
    {
        if (_exiting)
        {
            return;
        }

        _saveTimer.Stop();
        await _configOpLock.WaitAsync();
        try
        {
            var loaded = await _cliClient.GetConfigAsync();
            if (_exiting)
            {
                return;
            }

            _uiConfig = loaded;
            _uiConfig.AutoStart = AutoStartSwitch.IsOn;
            _configSignature = TryGetConfigSignature();
            ApplyConfigToUi(_uiConfig);
            await _daemonHost.SendReloadAsync();

            AppendLog("已通过 CLI 重新加载配置并通知守护核心热重载。");
            ShowNotice(InfoBarSeverity.Success, "配置已重载", _configPath);
        }
        catch (Exception ex)
        {
            AppendLog("重新加载配置失败：" + ex.Message);
            ShowNotice(InfoBarSeverity.Error, "重新加载配置失败", ex.Message);
        }
        finally
        {
            _configOpLock.Release();
        }
    }

    // ------------------------------------------------------------------
    // 守护核心事件、暂停、手动礼让与日志
    // ------------------------------------------------------------------

    private void OnDaemonReadyReceived(int pid, string version)
    {
        _dispatcherQueue.TryEnqueue(() =>
        {
            if (_exiting)
            {
                return;
            }

            DaemonPidText.Text = pid > 0
                ? $"守护核心 PID {pid} · v{(string.IsNullOrWhiteSpace(version) ? "2.0.0" : version)}"
                : "守护核心已就绪";
            AppendLog($"原生守护核心已就绪（PID {pid}，v{version}）。");
        });
    }

    private void OnDaemonStatusReceived(DaemonRuntimeStatus status)
    {
        _dispatcherQueue.TryEnqueue(() => HandleDaemonStatusOnUiThread(status));
    }

    private void OnDaemonRadialEventReceived(DaemonRadialEvent radialEvent)
    {
        // 保留轮盘事件订阅通道，避免在 30 行运行日志中刷屏。
    }

    private void OnDaemonLogReceived(string level, string message)
    {
        _dispatcherQueue.TryEnqueue(() =>
        {
            if (_exiting || string.IsNullOrWhiteSpace(message))
            {
                return;
            }

            var prefix = level.ToLowerInvariant() switch
            {
                "error" => "[核心错误] ",
                "warn" => "[核心警告] ",
                _ => string.Empty,
            };
            AppendLog(prefix + message);
        });
    }

    private void OnDaemonProcessExited(int exitCode)
    {
        _dispatcherQueue.TryEnqueue(() =>
        {
            if (_exiting)
            {
                return;
            }

            DaemonPidText.Text = $"守护核心已退出（代码 {exitCode}）";
        });
    }

    private void HandleDaemonStatusOnUiThread(DaemonRuntimeStatus status)
    {
        if (_exiting)
        {
            return;
        }

        _latestStatus = status;
        if (status.Pid > 0)
        {
            DaemonPidText.Text = $"守护核心 PID {status.Pid}";
        }

        ApplyStatusUi(status);
        LogStatusTransition(status);
        _ = RefreshFromExternalConfigIfChangedAsync();
    }

    private void ApplyStatusUi(DaemonRuntimeStatus status)
    {
        string badge;
        Color badgeColor;
        switch (status.State)
        {
            case DaemonRuntimeState.Active:
                badge = "运行中";
                badgeColor = Color.FromArgb(255, 22, 163, 74);
                break;
            case DaemonRuntimeState.YieldedToSteam:
                badge = "已礼让 Steam";
                badgeColor = Color.FromArgb(255, 217, 119, 6);
                break;
            case DaemonRuntimeState.Paused:
                badge = "已暂停";
                badgeColor = Color.FromArgb(255, 100, 116, 139);
                break;
            case DaemonRuntimeState.NoController:
                badge = "未连接手柄";
                badgeColor = Color.FromArgb(255, 37, 99, 235);
                break;
            case DaemonRuntimeState.Error:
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
            DaemonRuntimeState.Active => message.Length > 0
                ? message
                : "手柄已连接，正在把手柄输入映射为鼠标与键盘。",
            DaemonRuntimeState.YieldedToSteam => message.Length > 0
                ? message
                : "检测到 Steam 运行，已释放全部按键并让出控制权。",
            DaemonRuntimeState.Paused => message.Length > 0
                ? message
                : "已暂停接管，按键与手柄均已释放。",
            DaemonRuntimeState.NoController => message.Length > 0
                ? message
                : "未检测到已连接的 Steam Controller，等待手柄接入。",
            DaemonRuntimeState.Error => message.Length > 0 ? message : "引擎运行出错。",
            _ => message,
        };

        ControllerText.Text = status.State switch
        {
            DaemonRuntimeState.Active => string.IsNullOrWhiteSpace(status.ControllerName)
                ? "未知手柄"
                : status.ControllerName,
            DaemonRuntimeState.YieldedToSteam or DaemonRuntimeState.Paused => "已释放",
            DaemonRuntimeState.Error => string.IsNullOrWhiteSpace(status.ControllerName)
                ? "读取失败"
                : status.ControllerName,
            _ => "未连接",
        };

        SteamText.Text = status.SteamState switch
        {
            DaemonSteamState.NoSteam => "未运行",
            DaemonSteamState.SteamIdle => "已运行（桌面）",
            DaemonSteamState.InGame => "正在游戏中",
            _ => "未知",
        };

        if (status.InputBackend == DaemonInputBackendKind.VhfVirtualHid)
        {
            var verTag = string.IsNullOrWhiteSpace(status.VirtualHidVersion)
                ? string.Empty
                : $" (v{status.VirtualHidVersion})";
            InputBackendText.Text = "VHF 虚拟 HID" + verTag;
            InputBackendDetailText.Text = "驱动已就绪（穿透豆包 & UAC）";
            InputBackendDetailText.Visibility = Visibility.Visible;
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

    private static string BuildTrayTooltip(DaemonRuntimeState state)
    {
        return state switch
        {
            DaemonRuntimeState.Active => "Steam Controller 桌面鼠 · 运行中",
            DaemonRuntimeState.YieldedToSteam => "Steam Controller 桌面鼠 · 已礼让 Steam",
            DaemonRuntimeState.Paused => "Steam Controller 桌面鼠 · 已暂停",
            DaemonRuntimeState.NoController => "Steam Controller 桌面鼠 · 未连接手柄",
            DaemonRuntimeState.Error => "Steam Controller 桌面鼠 · 错误",
            _ => "Steam Controller 桌面鼠",
        };
    }

    private void LogStatusTransition(DaemonRuntimeStatus status)
    {
        var state = status.State;
        var message = status.LastMessage?.Trim() ?? string.Empty;
        var controller = status.ControllerName?.Trim() ?? string.Empty;

        if (_lastLoggedState != state)
        {
            var line = state switch
            {
                DaemonRuntimeState.Active => _lastLoggedState == DaemonRuntimeState.Paused
                    ? "已恢复接管：" + DisplayController(controller) + "。"
                    : _lastLoggedState == DaemonRuntimeState.YieldedToSteam
                        ? "已恢复接管：" + DisplayController(controller) + "。"
                        : "手柄已连接并开始接管：" + DisplayController(controller) + "。",
                DaemonRuntimeState.YieldedToSteam => "已礼让 Steam（已释放全部按键与手柄）。",
                DaemonRuntimeState.Paused => message.Length == 0 || message == "已暂停"
                    ? "已暂停接管，已释放全部按键与手柄。"
                    : message.StartsWith("系统休眠", StringComparison.Ordinal)
                        ? "系统休眠：已暂停注入并释放全部按键与手柄。"
                        : "已暂停接管：" + message,
                DaemonRuntimeState.NoController => _lastLoggedState == DaemonRuntimeState.Active
                    ? "手柄已断开或未连接，已释放全部按键。"
                    : "未检测到已连接的 Steam Controller，等待手柄接入。",
                DaemonRuntimeState.Error => "引擎错误：" + (message.Length == 0 ? "未知错误" : message),
                _ => message,
            };

            if (line.Length > 0)
            {
                AppendLog(line);
            }
        }
        else if (state == DaemonRuntimeState.Active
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
            if (status.InputBackend == DaemonInputBackendKind.VhfVirtualHid)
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

    private async void PauseToggleButton_Click(object sender, RoutedEventArgs e)
    {
        await TogglePauseAsync();
    }

    private async Task TogglePauseAsync()
    {
        if (_exiting)
        {
            return;
        }

        if (IsPausedForTray())
        {
            _userPaused = false;
            _pausedByPowerSuspend = false;
            await _daemonHost.SendResumeAsync();
            AppendLog("已请求恢复接管。");
        }
        else
        {
            _userPaused = true;
            await _daemonHost.SendPauseAsync();
            AppendLog("已请求暂停接管：正在释放全部按键与手柄。");
        }

        UpdatePauseButtonText();
    }

    private async void ManualYieldButton_Click(object sender, RoutedEventArgs e)
    {
        if (_exiting)
        {
            return;
        }

        _manualYieldActive = !_manualYieldActive;
        await _daemonHost.SendYieldAsync(_manualYieldActive);
        UpdateManualYieldButtonVisibility();
        AppendLog(_manualYieldActive
            ? "手动礼让已开启：已释放全部按键并让出控制权。"
            : "手动礼让已结束：正在收回手柄控制权。");
    }

    private bool IsPausedForTray()
    {
        return _userPaused || _latestStatus?.State == DaemonRuntimeState.Paused;
    }

    private void UpdatePauseButtonText()
    {
        PauseToggleButton.Content = IsPausedForTray() ? "恢复接管" : "暂停接管";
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
    // 开机自启（通过 desk-daemon.exe autostart --json）
    // ------------------------------------------------------------------

    private async Task InitializeAutoStartStateAsync()
    {
        var enabled = _uiConfig.AutoStart;
        string? error = null;
        try
        {
            var exePath = GetExecutablePath();
            var status = await _cliClient.GetAutoStartStatusAsync(exePath);
            enabled = status.Enabled;
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        if (_exiting)
        {
            return;
        }

        SetAutoStartSwitchSilently(enabled);
        AutoStartSwitch.IsEnabled = true;

        if (error is not null)
        {
            AppendLog("查询开机自启计划任务失败：" + error);
            return;
        }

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
            DaemonAutoStartStatusResponse resp;
            try
            {
                var exePath = GetExecutablePath();
                resp = await _cliClient.SetAutoStartAsync(wanted, exePath);
            }
            catch (Exception ex)
            {
                AppendLog((wanted ? "启用" : "关闭") + "开机静默自启失败：" + ex.Message);
                ShowNotice(InfoBarSeverity.Error, "开机自启设置失败", ex.Message);
                SetAutoStartSwitchSilently(!wanted);
                return;
            }

            var log = string.IsNullOrWhiteSpace(resp.Message)
                ? (wanted
                    ? "已启用开机静默自启（计划任务 HighestAvailable + --minimized）。"
                    : "已关闭开机静默自启：已移除计划任务。")
                : resp.Message!;

            await SaveConfigFieldsAsync(
                new[] { ("autoStart", wanted ? "true" : "false") },
                log,
                notifyReload: false);
            SetAutoStartSwitchSilently(wanted);
            ShowNotice(
                InfoBarSeverity.Success,
                "开机自启已更新",
                wanted ? "已注册计划任务，下次登录将静默驻留系统托盘。" : "已移除计划任务，下次登录不再自动启动。");
        }
        finally
        {
            _autoStartOperationInProgress = false;
            AutoStartSwitch.IsEnabled = true;
        }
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
    // Steam 模板同步与 Agent 接入（通过 desk-daemon.exe sync-steam --json）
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
            var resp = await _cliClient.InspectSteamAsync();
            if (_exiting)
            {
                return;
            }

            var report = resp.Inspection ?? new DaemonSteamLayoutReport
            {
                SteamDirectory = resp.SteamDirectory ?? resp.SteamDir,
                SteamDirectoryExists = resp.SteamDirectoryExists,
                Warnings = resp.Warnings,
            };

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
        await PreviewSteamSyncAsync(DaemonSteamTemplateMode.Mapped);
    }

    private async void SyncBlankSteamButton_Click(object sender, RoutedEventArgs e)
    {
        await PreviewSteamSyncAsync(DaemonSteamTemplateMode.BlankPassthrough);
    }

    private async Task PreviewSteamSyncAsync(DaemonSteamTemplateMode templateMode)
    {
        if (_syncBusy || _exiting)
        {
            return;
        }

        _syncBusy = true;
        UpdateSyncUiBusyState();
        try
        {
            var result = await _cliClient.PreviewSteamSyncAsync(templateMode);
            if (_exiting)
            {
                return;
            }

            _pendingSyncMode = templateMode;
            ShowSteamResult(FormatSyncResult(result, written: false), showConfirm: true);
            SyncConfirmHint.Text = templateMode == DaemonSteamTemplateMode.BlankPassthrough
                ? "清零布局预览完成，尚未写入。确认后写入 controller_triton_desk_mouse_blank.vdf。"
                : SteamSyncPreviewHint;
            AppendLog(templateMode == DaemonSteamTemplateMode.BlankPassthrough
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

        ShowMainWindow();
        if (_syncBusy)
        {
            AppendLog("已有 Steam 同步任务在进行中，请稍候。");
            return;
        }

        await WriteSteamTemplateAsync(DaemonSteamTemplateMode.Mapped);
    }

    private async Task WriteSteamTemplateAsync(DaemonSteamTemplateMode templateMode)
    {
        _syncBusy = true;
        UpdateSyncUiBusyState();
        try
        {
            var result = await _cliClient.ApplySteamSyncAsync(templateMode);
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

    private void UpdateBlankLayoutHintBar()
    {
        BlankLayoutHintBar.IsOpen = _uiConfig.SteamCoexistenceMode == DaemonSteamCoexistenceMode.OffOnlyInGame
                                    && _steamLayoutIsBlank == false;
    }

    private static bool? TryReadBlankLayoutState(DaemonSteamLayoutReport report)
    {
        if (!report.SteamDirectoryExists || string.IsNullOrEmpty(report.EffectiveLayoutPath))
        {
            return null;
        }

        return report.EffectiveLayoutIsBlank;
    }

    private async Task RefreshBlankLayoutHintAsync()
    {
        if (_exiting)
        {
            return;
        }

        if (_uiConfig.SteamCoexistenceMode != DaemonSteamCoexistenceMode.OffOnlyInGame)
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
            var resp = await _cliClient.InspectSteamAsync();
            if (_exiting)
            {
                return;
            }

            if (resp.Inspection is not null)
            {
                _steamLayoutIsBlank = TryReadBlankLayoutState(resp.Inspection);
                UpdateBlankLayoutHintBar();
            }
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

    private static string FormatInspectionReport(DaemonSteamLayoutReport report)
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

    private static string FormatSyncResult(DaemonSteamSyncResultResponse result, bool written)
    {
        var isBlank = string.Equals(result.TemplateMode, "BlankPassthrough", StringComparison.OrdinalIgnoreCase);
        var sb = new StringBuilder();
        sb.AppendLine(written ? "【Steam 模板 · 已写入并校验】" : "【Steam 模板 · 同步预览（尚未写入）】");
        sb.AppendLine("模板模式：" + (isBlank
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

    private void OpenConfigDirectoryButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var directory = Path.GetDirectoryName(_configPath);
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
    // 音频转震动驱动联动（通过 desk-daemon.exe audio-haptics --json）
    // ------------------------------------------------------------------

    private async Task RefreshAudioHapticsStatusAsync(bool logResult = false)
    {
        if (_exiting || _audioHapticsRefreshRunning)
        {
            return;
        }

        _audioHapticsRefreshRunning = true;
        try
        {
            var status = await _cliClient.GetAudioHapticsStatusAsync();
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

    private void ApplyAudioHapticsStatusUi(DaemonAudioHapticsStatusResponse status)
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

    private async void BrowseAudioHapticsButton_Click(object sender, RoutedEventArgs e)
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
        var saved = await SaveConfigFieldsAsync(
            new[] { ("audioHaptics.executablePath", selected) },
            "已选择并保存音频转震动路径：" + selected,
            notifyReload: false);
        if (saved)
        {
            _ = RefreshAudioHapticsStatusAsync();
        }
    }

    private async void SaveAudioHapticsPathButton_Click(object sender, RoutedEventArgs e)
    {
        if (_exiting || _audioHapticsBusy)
        {
            return;
        }

        var path = (AudioHapticsPathTextBox.Text ?? string.Empty).Trim();
        AudioHapticsPathTextBox.Text = path;
        var saved = await SaveConfigFieldsAsync(
            new[] { ("audioHaptics.executablePath", path) },
            path.Length == 0
                ? "已清空音频转震动路径配置。"
                : "已保存音频转震动路径：" + path,
            notifyReload: false);
        if (saved)
        {
            ShowNotice(InfoBarSeverity.Success, "音频转震动路径已保存", path.Length == 0 ? "已清空路径。" : path);
            _ = RefreshAudioHapticsStatusAsync();
        }
    }

    private async void AudioHapticsDisableLizardRescueCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressConfigEvents || _exiting)
        {
            return;
        }

        var enabled = AudioHapticsDisableLizardRescueCheckBox.IsChecked == true;
        var saved = await SaveConfigFieldsAsync(
            new[] { ("audioHaptics.disableLizardRescue", enabled ? "true" : "false") },
            enabled
                ? "已开启 SC_LIZARD_RESCUE=0 注入（避免 8 秒兜底干扰 Steam Input）。"
                : "已关闭 SC_LIZARD_RESCUE=0 注入。",
            notifyReload: false);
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
            var saved = await SaveConfigFieldsAsync(
                new[] { ("audioHaptics.executablePath", pathText) },
                pathText.Length == 0
                    ? "已保存音频转震动路径（空）。"
                    : "已保存音频转震动路径：" + pathText,
                notifyReload: false);
            if (!saved)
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

        try
        {
            var current = await _cliClient.GetAudioHapticsStatusAsync();
            if (_exiting)
            {
                return;
            }

            _latestAudioHapticsStatus = current;
            await ExecuteAudioHapticsActionAsync(start: !current.IsRunning, fromTray: true);
        }
        catch (Exception ex)
        {
            if (!_exiting)
            {
                AppendLog("托盘切换音频转震动失败：" + ex.Message);
            }
        }
    }

    private async Task ExecuteAudioHapticsActionAsync(bool start, bool fromTray)
    {
        _audioHapticsBusy = true;
        UpdateAudioHapticsBusyState();
        try
        {
            var result = start
                ? await _cliClient.StartAudioHapticsAsync()
                : await _cliClient.StopAudioHapticsAsync();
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
                AppendLog((start ? "启动" : "关闭") + "音频转震动失败：" + ex.Message);
                ShowNotice(InfoBarSeverity.Error, "音频转震动操作失败", ex.Message);
                _ = RefreshAudioHapticsStatusAsync();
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

    private static string GetDefaultConfigPath()
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SteamControllerDesk",
            "config.json");
    }

    private static string FormatNumber(double value)
    {
        return value.ToString("0.##", CultureInfo.InvariantCulture);
    }

    private static string FormatDeadzone(double value)
    {
        return value.ToString("0.####", CultureInfo.InvariantCulture);
    }

    private static string GetAppVersion()
    {
        var version = typeof(MainWindow).Assembly.GetName().Version;
        return version is null ? "2.0.0" : version.Major + "." + version.Minor + "." + version.Build;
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
        public BindingOption(string label, string action)
        {
            Label = label;
            Action = action;
        }

        public string Label { get; }

        public string Action { get; }
    }

    private sealed class SlotEditor
    {
        public SlotEditor(ComboBox combo, string canonicalButton, string label)
        {
            Combo = combo;
            CanonicalButton = canonicalButton;
            Label = label;
        }

        public ComboBox Combo { get; }

        public string CanonicalButton { get; }

        public string Label { get; }
    }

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
