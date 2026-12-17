namespace DeskMouse.Core.Config;

/// <summary>配置热重载事件参数，携带已经加载（并在必要时回退默认）的结果。</summary>
public sealed class ConfigChangedEventArgs : EventArgs
{
    /// <summary>由事件参数包装的加载结果。</summary>
    public ConfigChangedEventArgs(ConfigLoadResult result)
    {
        Result = result;
    }

    /// <summary>本次重新加载得到的配置与恢复信息。</summary>
    public ConfigLoadResult Result { get; }
}

/// <summary>
/// 监听配置文件变化并做防抖：短时间内的多次写入（例如编辑器保存 + 原子重命名）
/// 只会在安静 <c>debounce</c> 之后触发一次 <see cref="Changed"/>。
/// .NET <see cref="TimeProvider"/> 可注入，便于离线单测。
/// </summary>
public sealed class ConfigWatcher : IDisposable
{
    private readonly ConfigStore _store;
    private readonly FileSystemWatcher _watcher;
    private readonly ITimer _timer;
    private readonly TimeSpan _debounce;
    private readonly object _gate = new();
    private bool _disposed;

    /// <summary>配置在防抖窗口结束后重新加载完成时触发（线程池线程）。</summary>
    public event EventHandler<ConfigChangedEventArgs>? Changed;

    /// <summary>防抖时长。</summary>
    public TimeSpan Debounce => _debounce;

    /// <summary>被监视的配置文件路径。</summary>
    public string ConfigPath => _store.ConfigPath;

    /// <summary>创建并立即启动配置文件监视。</summary>
    public ConfigWatcher(ConfigStore store, TimeSpan? debounce = null, TimeProvider? timeProvider = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _debounce = debounce ?? TimeSpan.FromMilliseconds(300);
        if (_debounce < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(debounce), "防抖时长不能为负。");
        }

        var directory = Path.GetDirectoryName(store.ConfigPath) ?? ".";
        Directory.CreateDirectory(directory);

        _timer = (timeProvider ?? TimeProvider.System).CreateTimer(OnDebounceElapsed, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _watcher = new FileSystemWatcher(directory, Path.GetFileName(store.ConfigPath))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
            IncludeSubdirectories = false,
        };
        _watcher.Changed += OnFileSystemEvent;
        _watcher.Created += OnFileSystemEvent;
        _watcher.Deleted += OnFileSystemEvent;
        _watcher.Renamed += OnRenamed;
        _watcher.Error += OnWatcherError;
        _watcher.EnableRaisingEvents = true;
    }

    private void OnFileSystemEvent(object sender, FileSystemEventArgs e) => Schedule();

    private void OnRenamed(object sender, RenamedEventArgs e) => Schedule();

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        // 缓冲区溢出可能漏掉事件：按一次普通变化处理，让配置在防抖后重新读取。
        Schedule();
    }

    private void Schedule()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                _timer.Change(_debounce, Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException)
            {
                // 与 Dispose 竞争时直接忽略。
            }
        }
    }

    private void OnDebounceElapsed(object? state)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
        }

        ConfigLoadResult result;
        try
        {
            result = _store.LoadWithResult();
        }
        catch (Exception)
        {
            // 读取冲突（杀毒软件/编辑器短暂占用）等瞬时错误不终止监视；下一次保存会再次触发。
            return;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
        }

        try
        {
            Changed?.Invoke(this, new ConfigChangedEventArgs(result));
        }
        catch (Exception)
        {
            // 单个订阅者异常不应终止后台计时器回调。
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        try
        {
            _watcher.EnableRaisingEvents = false;
        }
        catch (Exception)
        {
            // 句柄可能已经失效，忽略即可。
        }

        _watcher.Changed -= OnFileSystemEvent;
        _watcher.Created -= OnFileSystemEvent;
        _watcher.Deleted -= OnFileSystemEvent;
        _watcher.Renamed -= OnRenamed;
        _watcher.Error -= OnWatcherError;
        _watcher.Dispose();
        _timer.Dispose();
    }
}
