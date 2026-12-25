using System.Diagnostics;
using System.Text;

namespace JiyuBox.Core;

/// <summary>
/// 键鼠锁解除（三层）：
///  1) WH_KEYBOARD_LL：极域自己的低级键盘钩子会吞键。本进程在钩子链头安装自己的钩子，
///     钩子过程直接 return 0 且不调用 CallNextHookEx —— 链在此结束，按键直接交给目标窗口，
///     极域的钩子收不到这个事件。此前返回 CallNextHookEx 让链继续走进极域的钩子，正是“解锁无效”的根因。
///  2) WH_MOUSE_LL 同理 + ClipCursor(NULL) 解除鼠标限制。
///  3) TDKeybd 内核驱动：DeviceIoControl(0x220000, TRUE) 放行（每秒重发）。
/// 钩子回调需要安装线程泵消息才会被调用，所以钩子线程带 PeekMessage/DispatchMessage 消息泵；
/// 每 300ms 重新安装一次，保证始终排在极域（可能周期性重装钩子）前面。
/// </summary>
public sealed class InputUnlockService : IDisposable
{
    private readonly Native.HookProc _hookDelegate;

    private Thread? _kbdThread;
    private Thread? _mouseThread;
    private Thread? _auxThread;
    private volatile bool _enabled;
    private long _kbdCycles;
    private long _mouseCycles;
    private long _hookCallbacks;
    private volatile bool _tdKeybdFound;
    private volatile bool _tdKeybdOk;
    private volatile string _driverMessage = "未尝试";

    public InputUnlockService()
    {
        _hookDelegate = OnHook;
    }

    public bool Enabled => _enabled;
    public bool TdKeybdFound => _tdKeybdFound;
    public bool TdKeybdOk => _tdKeybdOk;
    public string DriverMessage => _driverMessage;
    public long KeyboardHookCycles => Interlocked.Read(ref _kbdCycles);
    public long MouseHookCycles => Interlocked.Read(ref _mouseCycles);
    public long HookCallbacks => Interlocked.Read(ref _hookCallbacks);

    public string StatusSummary =>
        _enabled
            ? $"已解除（钩子 {Interlocked.Read(ref _kbdCycles)}/{Interlocked.Read(ref _mouseCycles)} 次，回调 {Interlocked.Read(ref _hookCallbacks)} 次，驱动: {(_tdKeybdOk ? "OK" : _driverMessage)}）"
            : "未处理";

    /// <summary>
    /// 低级钩子回调：直接返回 0，不调用 CallNextHookEx。
    /// 0 = 放行（交给目标窗口）；不调 CallNextHookEx = 不再把事件传给链上后面的钩子（极域的钩子）。
    /// </summary>
    private IntPtr OnHook(int nCode, IntPtr wParam, IntPtr lParam)
    {
        Interlocked.Increment(ref _hookCallbacks);
        return IntPtr.Zero;
    }

    public ActionOutcome Enable()
    {
        if (_enabled) return ActionOutcome.Ok("键鼠锁已处于解除状态", _driverMessage);

        _enabled = true;
        Interlocked.Exchange(ref _kbdCycles, 0);
        Interlocked.Exchange(ref _mouseCycles, 0);
        Interlocked.Exchange(ref _hookCallbacks, 0);

        _kbdThread = new Thread(KeyboardLoop) { IsBackground = true, Name = "PSBox.KbdHook" };
        _mouseThread = new Thread(MouseLoop) { IsBackground = true, Name = "PSBox.MouseHook" };
        _auxThread = new Thread(AuxLoop) { IsBackground = true, Name = "PSBox.InputAux" };
        _kbdThread.Start();
        _mouseThread.Start();
        _auxThread.Start();

        var ok = TryDriverUnlock();
        var msg = ok
            ? "键鼠锁已解除（链头钩子放行 + TDKeybd 驱动 + BlockInput/ClipCursor）"
            : "已启动链头钩子，但 TDKeybd 驱动未放行：" + _driverMessage;
        return ActionOutcome.Ok(msg, _driverMessage);
    }

    public ActionOutcome Disable()
    {
        if (!_enabled) return ActionOutcome.Ok("键鼠锁解除已处于关闭状态", "");
        _enabled = false;

        foreach (var t in new[] { _kbdThread, _mouseThread, _auxThread })
        {
            try { t?.Join(1000); } catch { /* 线程已退出 */ }
        }

        _kbdThread = _mouseThread = _auxThread = null;
        return ActionOutcome.Ok("已停止解除键鼠锁",
            $"钩子循环 {_kbdCycles}/{_mouseCycles} 次，钩子回调 {_hookCallbacks} 次");
    }

    private void KeyboardLoop()
    {
        var hMod = Native.GetModuleHandleW(null);
        while (_enabled)
        {
            var hook = Native.SetWindowsHookExW(Native.WH_KEYBOARD_LL, _hookDelegate, hMod, 0);
            if (hook == IntPtr.Zero)
            {
                Thread.Sleep(120);
                continue;
            }

            Interlocked.Increment(ref _kbdCycles);
            PumpFor(300);
            Native.UnhookWindowsHookEx(hook);
        }
    }

    private void MouseLoop()
    {
        var hMod = Native.GetModuleHandleW(null);
        while (_enabled)
        {
            var hook = Native.SetWindowsHookExW(Native.WH_MOUSE_LL, _hookDelegate, hMod, 0);
            Native.ClipCursor(IntPtr.Zero);
            if (hook == IntPtr.Zero)
            {
                Thread.Sleep(120);
                continue;
            }

            Interlocked.Increment(ref _mouseCycles);
            PumpFor(300);
            Native.UnhookWindowsHookEx(hook);
            Native.ClipCursor(IntPtr.Zero);
        }
    }

    private void AuxLoop()
    {
        var tick = 0;
        while (_enabled)
        {
            Native.BlockInput(false);
            Native.ClipCursor(IntPtr.Zero);

            // 驱动放行每 1 秒重发一次，防止极域重新上锁
            if (tick++ % 5 == 0)
            {
                TryDriverUnlock();
            }
            Thread.Sleep(200);
        }
    }

    /// <summary>在自己的线程上泵消息，让低级钩子回调有机会被调用。</summary>
    private void PumpFor(int milliseconds)
    {
        var sw = Stopwatch.StartNew();
        while (_enabled && sw.ElapsedMilliseconds < milliseconds)
        {
            while (Native.PeekMessageW(out var msg, IntPtr.Zero, 0, 0, 1))
            {
                Native.TranslateMessage(ref msg);
                Native.DispatchMessageW(ref msg);
            }
            Thread.Sleep(2);
        }
    }

    private bool TryDriverUnlock()
    {
        var h = Native.CreateFileW(@"\\.\TDKeybd",
            Native.GENERIC_READ | Native.GENERIC_WRITE, Native.FILE_SHARE_READ,
            IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);

        if (h == IntPtr.Zero || h == new IntPtr(-1))
        {
            var err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
            _tdKeybdFound = false;
            _tdKeybdOk = false;
            _driverMessage = err == 2
                ? @"未找到 \\.\TDKeybd（键盘驱动未加载）"
                : $@"打开 \\.\TDKeybd 失败，Win32={err}";
            return false;
        }

        try
        {
            _tdKeybdFound = true;
            int enable = 1; // TRUE
            var ok = Native.DeviceIoControl(h, Native.TDKEYBD_UNLOCK_IOCTL, ref enable, sizeof(int),
                IntPtr.Zero, 0, out _, IntPtr.Zero);
            _tdKeybdOk = ok;
            _driverMessage = ok
                ? "TDKeybd IOCTL 0x220000=TRUE 成功"
                : $"TDKeybd IOCTL 失败，Win32={System.Runtime.InteropServices.Marshal.GetLastWin32Error()}";
            return ok;
        }
        finally
        {
            Native.CloseHandle(h);
        }
    }

    public void Dispose() => Disable();
}

/// <summary>让本程序窗口对截屏隐身（Win10 2004+ 生效）。</summary>
public static class CaptureProtector
{
    public static bool Apply(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        if (Native.SetWindowDisplayAffinity(hwnd, Native.WDA_EXCLUDEFROMCAPTURE)) return true;
        return Native.SetWindowDisplayAffinity(hwnd, Native.WDA_MONITOR);
    }

    public static void Clear(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero) Native.SetWindowDisplayAffinity(hwnd, Native.WDA_NONE);
    }
}

/// <summary>极简日志：本地文件 + 内存事件，供 UI 展示。</summary>
public sealed class Logger
{
    private readonly object _lock = new();
    private readonly string _file;

    public event Action<string>? Appended;

    public Logger(string? directory = null)
    {
        directory ??= Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PSBox", "logs");
        Directory.CreateDirectory(directory);
        _file = Path.Combine(directory, $"psbox-{DateTime.Now:yyyyMMdd}.log");
    }

    public string LogFile => _file;

    public void Info(string message) => Write("INFO", message);
    public void Warn(string message) => Write("WARN", message);
    public void Error(string message) => Write("ERR ", message);

    private void Write(string level, string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss.fff}][{level}] {message}";
        lock (_lock)
        {
            try { File.AppendAllText(_file, line + Environment.NewLine, Encoding.UTF8); }
            catch { /* 日志失败不能影响主流程 */ }
        }
        Appended?.Invoke(line);
    }
}
