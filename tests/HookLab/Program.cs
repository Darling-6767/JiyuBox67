using System.Diagnostics;
using System.Runtime.InteropServices;
using JiyuBox.Core;
using WinForms = System.Windows.Forms;

namespace HookLab;

/// <summary>
/// 验证低级键盘钩子链：模拟极域“吞键”的 WH_KEYBOARD_LL 钩子 + 本工具的链头钩子。
/// 断言：只有阻断钩子时按键收不到；启用 InputUnlockService 后按键能到达目标窗口。
/// 这是复现“解除输入锁无效”的最小反馈回路。
/// </summary>
internal static class Program
{
    private const byte VK_A = 0x41;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    private static readonly Native.HookProc BlockerProc = BlockHook;
    private static int _keyCount;
    private static volatile bool _blockerRun;
    private static Thread? _blockerThread;
    private static IntPtr _blockerHook;

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    [STAThread]
    private static int Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        WinForms.Application.EnableVisualStyles();

        var form = new WinForms.Form
        {
            Text = "HookLab",
            Width = 360,
            Height = 200,
            TopMost = true,
            KeyPreview = true,
            StartPosition = WinForms.FormStartPosition.CenterScreen
        };
        form.KeyDown += (_, e) =>
        {
            if (e.KeyCode == WinForms.Keys.A) _keyCount++;
        };

        form.Shown += async (_, _) =>
        {
            try { await RunAsync(form); }
            catch (Exception ex) { Console.WriteLine("异常: " + ex); }
            finally { StopBlocker(); form.Close(); }
        };

        WinForms.Application.Run(form);
        return 0;
    }

    private static async Task RunAsync(WinForms.Form form)
    {
        form.Activate();
        await Task.Delay(400);

        var noHook = PressA();
        Console.WriteLine($"1. 无钩子：按键到达 = {noHook}");

        StartBlocker();
        await Task.Delay(300);
        var blocked = PressA();
        Console.WriteLine($"2. 仅阻断钩子：按键到达 = {blocked}（应为 False）");

        using var unlock = new InputUnlockService();
        var en = unlock.Enable();
        await Task.Delay(450);
        var withUnlock = PressA();
        await Task.Delay(120);
        var callbacks = unlock.HookCallbacks;
        Console.WriteLine($"3. 启用解锁：按键到达 = {withUnlock}，钩子回调次数 = {callbacks}，驱动 = {unlock.DriverMessage}");
        Console.WriteLine($"   Enable: {en.Message}");

        unlock.Disable();
        await Task.Delay(400);
        var afterDisable = PressA();
        Console.WriteLine($"4. 停止解锁：按键到达 = {afterDisable}（应为 False）");

        var pass = noHook && !blocked && withUnlock && callbacks > 0 && !afterDisable;
        Console.WriteLine(pass ? "HOOKLAB: PASS" : "HOOKLAB: FAIL");
    }

    private static bool PressA()
    {
        var before = _keyCount;
        keybd_event(VK_A, 0, 0, UIntPtr.Zero);
        Thread.Sleep(25);
        keybd_event(VK_A, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 400)
        {
            WinForms.Application.DoEvents();
            Thread.Sleep(10);
            if (_keyCount > before) return true;
        }
        return _keyCount > before;
    }

    private static IntPtr BlockHook(int nCode, IntPtr wParam, IntPtr lParam) => (IntPtr)1;

    private static void StartBlocker()
    {
        _blockerRun = true;
        _blockerThread = new Thread(() =>
        {
            var hMod = Native.GetModuleHandleW(null);
            _blockerHook = Native.SetWindowsHookExW(Native.WH_KEYBOARD_LL, BlockerProc, hMod, 0);
            while (_blockerRun)
            {
                while (Native.PeekMessageW(out var msg, IntPtr.Zero, 0, 0, 1))
                {
                    Native.TranslateMessage(ref msg);
                    Native.DispatchMessageW(ref msg);
                }
                Thread.Sleep(2);
            }
            if (_blockerHook != IntPtr.Zero) Native.UnhookWindowsHookEx(_blockerHook);
            _blockerHook = IntPtr.Zero;
        })
        { IsBackground = true, Name = "HookLab.Blocker" };
        _blockerThread.Start();
    }

    private static void StopBlocker()
    {
        _blockerRun = false;
        try { _blockerThread?.Join(800); } catch { }
    }
}
