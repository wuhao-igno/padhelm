using System.Reflection;
using System.Runtime.InteropServices;

namespace DeskMouse.Core.Input;

/// <summary>
/// 精简的 SDL3 P/Invoke 声明（CallingConvention.Cdecl）与 SDL3.dll 定位器。
/// 只声明Padhelm 需要的手柄/触控板 API，不链接 SDL 的窗口、音频或渲染模块。
/// </summary>
internal static class Sdl3Native
{
    internal const string LibraryName = "SDL3.dll";

    /// <summary>SDL_INIT_GAMEPAD（隐含 SDL_INIT_JOYSTICK）：只初始化手柄子系统。</summary>
    internal const uint InitGamepad = 0x00002000;

    /// <summary>SDL3 3.4.22 的 hint 实际字符串值（见 SDL_hints.h 的 SDL_HINT_JOYSTICK_HIDAPI_STEAM 宏）。</summary>
    internal const string HintJoystickHidapiSteam = "SDL_JOYSTICK_HIDAPI_STEAM";

    /// <summary>需求文本中使用的字面量；作为兼容性兜底一并设置（SDL 对未知 hint 名是 no-op）。</summary>
    internal const string HintJoystickHidapiSteamLiteral = "SDL_HINT_JOYSTICK_HIDAPI_STEAM";

    internal const string HintJoystickHidapi = "SDL_JOYSTICK_HIDAPI";

    /// <summary>窗口失去焦点（后台/托盘驻留）时仍持续刷新手柄输入。</summary>
    internal const string HintJoystickAllowBackgroundEvents = "SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS";

    internal const ushort ValveVendorId = 0x28DE;

    // SDL_GamepadButton 枚举值（SDL_gamepad.h，SDL 3.4.22）。
    internal const int ButtonSouth = 0;
    internal const int ButtonEast = 1;
    // SDL main 的 SDL_hidapi_steam_triton.c：TRITON_LBUTTON_X → SDL_GAMEPAD_BUTTON_WEST（即物理 X），映射无误。
    internal const int ButtonWest = 2;
    internal const int ButtonNorth = 3;
    internal const int ButtonBack = 4;
    internal const int ButtonGuide = 5;
    internal const int ButtonStart = 6;
    internal const int ButtonLeftStick = 7;
    internal const int ButtonRightStick = 8;
    internal const int ButtonLeftShoulder = 9;
    internal const int ButtonRightShoulder = 10;
    internal const int ButtonDpadUp = 11;
    internal const int ButtonDpadDown = 12;
    internal const int ButtonDpadLeft = 13;
    internal const int ButtonDpadRight = 14;
    internal const int ButtonMisc1 = 15;
    internal const int ButtonRightPaddle1 = 16;
    internal const int ButtonLeftPaddle1 = 17;
    internal const int ButtonRightPaddle2 = 18;
    internal const int ButtonLeftPaddle2 = 19;
    internal const int ButtonTouchpad = 20;
    internal const int ButtonMisc2 = 21;
    internal const int GamepadButtonCount = ControllerState.RawSdlButtonCount;

    // SDL_GamepadAxis 枚举值（SDL_gamepad.h，SDL 3.4.22）。
    internal const int AxisLeftTrigger = 4;
    internal const int AxisRightTrigger = 5;
    internal const int AxisRightX = 2;
    internal const int AxisRightY = 3;

    private static readonly object ResolverGate = new();
    private static readonly List<string> ExtraDirectories = new();
    private static bool _resolverInstalled;

    /// <summary>
    /// 安装 SDL3.dll 解析器：按 显式目录 → 环境变量 → 应用目录及向上若干层里的
    /// <c>native/win-x64/SDL3.dll</c> 顺序探测，最后回退系统默认搜索。
    /// 必须在任何 SDL3 P/Invoke 调用之前执行（<see cref="Sdl3ControllerBackend"/> 构造时会调用）。
    /// </summary>
    internal static void EnsureResolver(string? sdlDirectory = null)
    {
        lock (ResolverGate)
        {
            if (!string.IsNullOrWhiteSpace(sdlDirectory))
            {
                var full = Path.GetFullPath(sdlDirectory);
                if (!ExtraDirectories.Contains(full, StringComparer.OrdinalIgnoreCase))
                {
                    ExtraDirectories.Add(full);
                }
            }

            if (_resolverInstalled)
            {
                return;
            }

            try
            {
                NativeLibrary.SetDllImportResolver(typeof(Sdl3Native).Assembly, ResolveSdl3);
            }
            catch (InvalidOperationException)
            {
                // 同一程序集只允许设置一次；已有解析器时说明此前已装好。
            }

            _resolverInstalled = true;
        }
    }

    private static IntPtr ResolveSdl3(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!IsSdl3Name(libraryName))
        {
            return IntPtr.Zero;
        }

        foreach (var candidate in EnumerateCandidates())
        {
            if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out var handle))
            {
                return handle;
            }
        }

        // 最后交给系统默认探测（应用目录 / PATH 等）。
        return NativeLibrary.TryLoad(libraryName, assembly, searchPath, out var systemHandle) ? systemHandle : IntPtr.Zero;
    }

    private static bool IsSdl3Name(string name)
    {
        return name.Equals("SDL3.dll", StringComparison.OrdinalIgnoreCase)
               || name.Equals("SDL3", StringComparison.OrdinalIgnoreCase)
               || name.Equals("libSDL3.so", StringComparison.OrdinalIgnoreCase)
               || name.Equals("libSDL3.dylib", StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> EnumerateCandidates()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new List<string>();

        lock (ResolverGate)
        {
            directories.AddRange(ExtraDirectories);
        }

        var envPath = Environment.GetEnvironmentVariable("DESK_MOUSE_SDL3_PATH");
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            // 环境变量允许直接给 dll 文件或所在目录。
            if (File.Exists(envPath))
            {
                yield return Path.GetFullPath(envPath);
            }
            else
            {
                directories.Add(envPath);
            }
        }

        var envDir = Environment.GetEnvironmentVariable("DESK_MOUSE_SDL3_DIR");
        if (!string.IsNullOrWhiteSpace(envDir))
        {
            directories.Add(envDir);
        }

        directories.Add(AppContext.BaseDirectory);
        var assemblyDir = Path.GetDirectoryName(typeof(Sdl3Native).Assembly.Location);
        if (!string.IsNullOrEmpty(assemblyDir))
        {
            directories.Add(assemblyDir);
        }

        var roots = new List<string>();
        foreach (var directory in directories)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                continue;
            }

            try
            {
                roots.Add(Path.GetFullPath(directory));
            }
            catch (Exception)
            {
                // 非法路径直接跳过。
            }
        }

        roots.Add(Path.GetFullPath(Environment.CurrentDirectory));

        foreach (var root in roots)
        {
            var current = new DirectoryInfo(root);
            for (var depth = 0; depth < 12 && current is not null; depth++)
            {
                var candidates = new[]
                {
                    Path.Combine(current.FullName, "SDL3.dll"),
                    Path.Combine(current.FullName, "native", "win-x64", "SDL3.dll"),
                    Path.Combine(current.FullName, "native", "x64", "SDL3.dll"),
                };

                foreach (var candidate in candidates)
                {
                    if (seen.Add(candidate))
                    {
                        yield return candidate;
                    }
                }

                current = current.Parent;
            }
        }
    }

    internal static string GetErrorText()
    {
        var ptr = SDL_GetError();
        return ptr == IntPtr.Zero ? string.Empty : (Marshal.PtrToStringUTF8(ptr) ?? string.Empty);
    }

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool SDL_Init(uint flags);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern void SDL_Quit();

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool SDL_SetHint(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern IntPtr SDL_GetError();

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern IntPtr SDL_GetGamepads(out int count);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern void SDL_free(IntPtr mem);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool SDL_IsGamepad(uint instanceId);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern IntPtr SDL_OpenGamepad(uint instanceId);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern void SDL_CloseGamepad(IntPtr gamepad);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern IntPtr SDL_GetGamepadName(IntPtr gamepad);

    /// <summary>SDL 正在使用的这条手柄接口的精确 HID 设备路径（UTF-8，SDL 3.4.22 导出）。</summary>
    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern IntPtr SDL_GetGamepadPath(IntPtr gamepad);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern uint SDL_GetGamepadID(IntPtr gamepad);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern ushort SDL_GetGamepadVendorForID(uint instanceId);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern ushort SDL_GetGamepadProductForID(uint instanceId);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern IntPtr SDL_GetGamepadNameForID(uint instanceId);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool SDL_GamepadConnected(IntPtr gamepad);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern void SDL_UpdateGamepads();

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool SDL_GetGamepadButton(IntPtr gamepad, int button);

    /// <summary>读取手柄轴原始值（Sint16，-32768..32767）。</summary>
    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern short SDL_GetGamepadAxis(IntPtr gamepad, int axis);

    /// <summary>
    /// 向 SDL 当前打开的手柄发送一段手柄效果数据（SDL3 导出）。v1.2.0 用于在安全时机
    /// 向 Triton 发送 64 字节的 Lizard Mode 恢复帧；失败时由调用方降级到 HID 特征报告。
    /// </summary>
    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool SDL_SendGamepadEffect(IntPtr gamepad, byte[] data, int size);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int SDL_GetNumGamepadTouchpads(IntPtr gamepad);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int SDL_GetNumGamepadTouchpadFingers(IntPtr gamepad, int touchpad);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool SDL_GetGamepadTouchpadFinger(
        IntPtr gamepad,
        int touchpad,
        int finger,
        out byte down,
        out float x,
        out float y,
        out float pressure);

    // ---- SDL HIDAPI（用于向同一手柄接口写 Triton 0x82 触觉输出报告） ----

    /// <summary>以共享方式打开 HID 设备（路径来自 SDL_GetGamepadPath；SDL 3.4.22 导出）。</summary>
    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern IntPtr SDL_hid_open_path([MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    /// <summary>写输出报告；第一字节必须是报告 ID（0x82）。Windows 下返回值可能被补齐到 64。</summary>
    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int SDL_hid_write(IntPtr dev, byte[] data, nuint length);

    /// <summary>发送 HID 特征报告；第一字节必须是报告 ID（Triton 恢复帧以 0x01 开头）。</summary>
    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int SDL_hid_send_feature_report(IntPtr dev, byte[] data, nuint length);

    /// <summary>关闭由 SDL_hid_open_path 打开的 HID 句柄。</summary>
    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    internal static extern int SDL_hid_close(IntPtr dev);
}
