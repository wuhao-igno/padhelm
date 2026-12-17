using System.ComponentModel;
using System.Runtime.InteropServices;
using DeskMouse.Core.Input;
using DeskMouse.Core.Input.Vhf;

namespace DeskMouse.VhfSetup;

/// <summary>单次 WH_KEYBOARD_LL 钩子捕获到的键盘事件样本。</summary>
internal sealed record KeyProbeSample(
    uint VkCode,
    uint ScanCode,
    uint Flags,
    bool IsInjected,
    bool IsLowerIlInjected,
    bool IsExtended,
    bool IsKeyUp);

/// <summary>单次 WH_MOUSE_LL 钩子捕获到的鼠标移动样本。</summary>
internal sealed record MouseProbeSample(
    int X,
    int Y,
    uint Flags,
    bool IsInjected);

/// <summary>verify-probe 实机验收探针的完整结果。</summary>
internal sealed record VerifyProbeResult(
    bool Ok,
    string KeyName,
    uint ExpectedVkCode,
    string? DriverVersion,
    bool VhfKeyboardPassed,
    KeyProbeSample? VhfKeyDownSample,
    bool SendInputControlPassed,
    KeyProbeSample? SendInputKeyDownSample,
    bool VhfMousePassed,
    MouseProbeSample? VhfMouseSample,
    string? Error);

/// <summary>
/// 实机验收探针：注册临时 <c>WH_KEYBOARD_LL</c> 与 <c>WH_MOUSE_LL</c> 钩子，
/// 分别通过 VHF 虚拟键盘与 <c>SendInput</c> 正对照发送同一无害按键，
/// 校验 VHF 注入的 <c>LLKHF_INJECTED == 0</c> 且 <c>SendInput</c> 的 <c>LLKHF_INJECTED == 0x10</c>，
/// 并验证一次相对鼠标微位移（+1 / -1 像素回正）报告。
/// </summary>
internal static class VerifyProbeRunner
{
    private const int WhKeyboardLl = 13;
    private const int WhMouseLl = 14;
    private const uint WmQuit = 0x0012;
    private const uint WmMouseMove = 0x0200;
    private const uint PmNoRemove = 0x0000;
    private const uint LlkhfExtended = 0x01;
    private const uint LlkhfLowerIlInjected = 0x02;
    private const uint LlkhfInjected = 0x10;
    private const uint LlkhfUp = 0x80;
    private const uint LlmhfInjected = 0x01;

    public static VerifyProbeResult Run(VirtualKeyCode targetKey)
    {
        if (!HidUsageMap.TryMap(targetKey, out _))
        {
            return new VerifyProbeResult(
                Ok: false,
                KeyName: KeyNameCatalog.GetCanonicalName(targetKey),
                ExpectedVkCode: (uint)targetKey,
                DriverVersion: null,
                VhfKeyboardPassed: false,
                VhfKeyDownSample: null,
                SendInputControlPassed: false,
                SendInputKeyDownSample: null,
                VhfMousePassed: false,
                VhfMouseSample: null,
                Error: $"按键 {targetKey} 不属于标准 Boot 键盘报告（Usage Page 0x07），请改用 F24 或 RightControl。");
        }

        using var vhf = new VhfHidClient();
        if (!vhf.TryEnsureConnected())
        {
            return new VerifyProbeResult(
                Ok: false,
                KeyName: KeyNameCatalog.GetCanonicalName(targetKey),
                ExpectedVkCode: (uint)targetKey,
                DriverVersion: null,
                VhfKeyboardPassed: false,
                VhfKeyDownSample: null,
                SendInputControlPassed: false,
                SendInputKeyDownSample: null,
                VhfMousePassed: false,
                VhfMouseSample: null,
                Error: vhf.LastError ?? "无法连接 DeskMouse VHF 驱动控制接口。");
        }

        var driverVersion = vhf.DriverVersion?.VersionText;
        using var win32 = new Win32InputInjector();
        var tracker = new KeyboardStateTracker();

        var gate = new object();
        var keySamples = new List<KeyProbeSample>();
        var mouseSamples = new List<MouseProbeSample>();
        var keyDownEvent = new ManualResetEventSlim(false);
        var mouseMoveEvent = new ManualResetEventSlim(false);
        var hookReadyEvent = new ManualResetEventSlim(false);
        Exception? hookThreadError = null;
        uint hookThreadId = 0;

        var targetVk = (uint)targetKey;

        Native.LowLevelProc kbdProc = (nCode, wParam, lParam) =>
        {
            if (nCode >= 0)
            {
                var data = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
                if (data.VkCode == targetVk)
                {
                    var sample = new KeyProbeSample(
                        data.VkCode,
                        data.ScanCode,
                        data.Flags,
                        (data.Flags & LlkhfInjected) != 0,
                        (data.Flags & LlkhfLowerIlInjected) != 0,
                        (data.Flags & LlkhfExtended) != 0,
                        (data.Flags & LlkhfUp) != 0);
                    lock (gate)
                    {
                        keySamples.Add(sample);
                    }

                    if (!sample.IsKeyUp)
                    {
                        keyDownEvent.Set();
                    }
                }
            }

            return Native.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        };

        Native.LowLevelProc mouseProc = (nCode, wParam, lParam) =>
        {
            if (nCode >= 0 && (uint)wParam == WmMouseMove)
            {
                var data = Marshal.PtrToStructure<MsLlHookStruct>(lParam);
                var sample = new MouseProbeSample(
                    data.X,
                    data.Y,
                    data.Flags,
                    (data.Flags & LlmhfInjected) != 0);
                lock (gate)
                {
                    mouseSamples.Add(sample);
                }

                mouseMoveEvent.Set();
            }

            return Native.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
        };

        var hookThread = new Thread(() =>
        {
            IntPtr kbdHook = IntPtr.Zero;
            IntPtr mouseHook = IntPtr.Zero;
            try
            {
                // 先强制创建消息队列
                Native.PeekMessageW(out _, IntPtr.Zero, 0, 0, PmNoRemove);
                hookThreadId = Native.GetCurrentThreadId();

                var hModule = Native.GetModuleHandleW(null);
                kbdHook = Native.SetWindowsHookExW(WhKeyboardLl, kbdProc, hModule, 0);
                if (kbdHook == IntPtr.Zero)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "安装 WH_KEYBOARD_LL 钩子失败。");
                }

                mouseHook = Native.SetWindowsHookExW(WhMouseLl, mouseProc, hModule, 0);
                if (mouseHook == IntPtr.Zero)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "安装 WH_MOUSE_LL 钩子失败。");
                }

                hookReadyEvent.Set();

                while (Native.GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
                {
                    Native.TranslateMessage(ref msg);
                    Native.DispatchMessageW(ref msg);
                }
            }
            catch (Exception ex)
            {
                hookThreadError = ex;
                hookReadyEvent.Set();
            }
            finally
            {
                if (kbdHook != IntPtr.Zero)
                {
                    Native.UnhookWindowsHookEx(kbdHook);
                }

                if (mouseHook != IntPtr.Zero)
                {
                    Native.UnhookWindowsHookEx(mouseHook);
                }
            }
        })
        {
            IsBackground = true,
            Name = "DeskMouse.VhfSetup.LowLevelHook",
        };
        hookThread.Start();

        try
        {
            if (!hookReadyEvent.Wait(TimeSpan.FromSeconds(3)) || hookThreadError is not null)
            {
                return new VerifyProbeResult(
                    Ok: false,
                    KeyName: KeyNameCatalog.GetCanonicalName(targetKey),
                    ExpectedVkCode: targetVk,
                    DriverVersion: driverVersion,
                    VhfKeyboardPassed: false,
                    VhfKeyDownSample: null,
                    SendInputControlPassed: false,
                    SendInputKeyDownSample: null,
                    VhfMousePassed: false,
                    VhfMouseSample: null,
                    Error: hookThreadError?.Message ?? "低级输入钩子线程初始化超时。");
            }

            // ----------------------------------------------------------
            // 1. VHF 虚拟键盘通道（预期 LLKHF_INJECTED == 0）
            // ----------------------------------------------------------
            lock (gate)
            {
                keySamples.Clear();
            }
            keyDownEvent.Reset();

            tracker.KeyDown(targetKey);
            if (!vhf.SubmitKeyboardReport(tracker.ToReportBytes()))
            {
                return Fail("发送 VHF 键盘按下报告失败：" + vhf.LastError);
            }

            Thread.Sleep(40);
            tracker.KeyUp(targetKey);
            vhf.SubmitKeyboardReport(tracker.ToReportBytes());

            keyDownEvent.Wait(TimeSpan.FromSeconds(1));
            Thread.Sleep(60);

            KeyProbeSample? vhfDown;
            lock (gate)
            {
                vhfDown = keySamples.FirstOrDefault(s => !s.IsKeyUp);
            }

            var vhfKeyOk = vhfDown is not null && !vhfDown.IsInjected && (vhfDown.Flags & LlkhfInjected) == 0;

            // ----------------------------------------------------------
            // 2. SendInput 正对照（预期 LLKHF_INJECTED == 0x10）
            // ----------------------------------------------------------
            lock (gate)
            {
                keySamples.Clear();
            }
            keyDownEvent.Reset();

            win32.Key(targetKey, down: true);
            Thread.Sleep(40);
            win32.Key(targetKey, down: false);

            keyDownEvent.Wait(TimeSpan.FromSeconds(1));
            Thread.Sleep(60);

            KeyProbeSample? sendInputDown;
            lock (gate)
            {
                sendInputDown = keySamples.FirstOrDefault(s => !s.IsKeyUp);
            }

            var sendInputOk = sendInputDown is not null
                              && sendInputDown.IsInjected
                              && (sendInputDown.Flags & LlkhfInjected) == LlkhfInjected;

            // ----------------------------------------------------------
            // 3. VHF 相对鼠标微位移回正验证（+1 / -1 px，预期 LLMHF_INJECTED == 0）
            // ----------------------------------------------------------
            lock (gate)
            {
                mouseSamples.Clear();
            }
            mouseMoveEvent.Reset();

            var mouseOk = vhf.SubmitMouseReport(VhfProtocol.BuildMouseReport(0, 1, 0, 0, 0));
            Thread.Sleep(20);
            mouseOk &= vhf.SubmitMouseReport(VhfProtocol.BuildMouseReport(0, -1, 0, 0, 0));

            mouseMoveEvent.Wait(TimeSpan.FromSeconds(1));
            Thread.Sleep(40);

            MouseProbeSample? vhfMouseSample;
            lock (gate)
            {
                vhfMouseSample = mouseSamples.FirstOrDefault();
            }

            var vhfMousePassed = mouseOk && vhfMouseSample is not null && !vhfMouseSample.IsInjected;

            var allPassed = vhfKeyOk && sendInputOk && vhfMousePassed;
            string? summaryError = null;
            if (!allPassed)
            {
                var reasons = new List<string>();
                if (!vhfKeyOk)
                {
                    reasons.Add(vhfDown is null
                        ? "WH_KEYBOARD_LL 未收到 VHF 虚拟键盘按键事件"
                        : $"VHF 键盘事件的 flags=0x{vhfDown.Flags:X2} 仍包含 LLKHF_INJECTED");
                }

                if (!sendInputOk)
                {
                    reasons.Add(sendInputDown is null
                        ? "WH_KEYBOARD_LL 未收到 SendInput 对照按键事件"
                        : $"SendInput 对照事件的 flags=0x{sendInputDown.Flags:X2} 未设置 LLKHF_INJECTED (0x10)");
                }

                if (!vhfMousePassed)
                {
                    reasons.Add(vhfMouseSample is null
                        ? "WH_MOUSE_LL 未收到 VHF 鼠标移动事件"
                        : $"VHF 鼠标事件的 flags=0x{vhfMouseSample.Flags:X2} 包含 LLMHF_INJECTED");
                }

                summaryError = string.Join("；", reasons);
            }

            return new VerifyProbeResult(
                Ok: allPassed,
                KeyName: KeyNameCatalog.GetCanonicalName(targetKey),
                ExpectedVkCode: targetVk,
                DriverVersion: driverVersion,
                VhfKeyboardPassed: vhfKeyOk,
                VhfKeyDownSample: vhfDown,
                SendInputControlPassed: sendInputOk,
                SendInputKeyDownSample: sendInputDown,
                VhfMousePassed: vhfMousePassed,
                VhfMouseSample: vhfMouseSample,
                Error: summaryError);

            VerifyProbeResult Fail(string err) => new(
                Ok: false,
                KeyName: KeyNameCatalog.GetCanonicalName(targetKey),
                ExpectedVkCode: targetVk,
                DriverVersion: driverVersion,
                VhfKeyboardPassed: false,
                VhfKeyDownSample: null,
                SendInputControlPassed: false,
                SendInputKeyDownSample: null,
                VhfMousePassed: false,
                VhfMouseSample: null,
                Error: err);
        }
        finally
        {
            try
            {
                vhf.ReleaseAll();
            }
            catch
            {
                // 尽力释放。
            }

            try
            {
                win32.ReleaseAll();
            }
            catch
            {
                // 尽力释放。
            }

            if (hookThreadId != 0)
            {
                Native.PostThreadMessageW(hookThreadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
            }

            hookThread.Join(TimeSpan.FromSeconds(2));
            GC.KeepAlive(kbdProc);
            GC.KeepAlive(mouseProc);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public uint VkCode;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public UIntPtr DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MsLlHookStruct
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public UIntPtr DwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public IntPtr Hwnd;
        public uint Message;
        public IntPtr WParam;
        public IntPtr LParam;
        public uint Time;
        public int PtX;
        public int PtY;
    }

    private static class Native
    {
        internal delegate IntPtr LowLevelProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        internal static extern IntPtr SetWindowsHookExW(int idHook, LowLevelProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        internal static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        internal static extern int GetMessageW(out Msg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool PeekMessageW(out Msg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool TranslateMessage(ref Msg lpMsg);

        [DllImport("user32.dll")]
        internal static extern IntPtr DispatchMessageW(ref Msg lpMsg);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool PostThreadMessageW(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        internal static extern IntPtr GetModuleHandleW(string? lpModuleName);

        [DllImport("kernel32.dll")]
        internal static extern uint GetCurrentThreadId();
    }
}
