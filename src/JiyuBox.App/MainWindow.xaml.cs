using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using Application = System.Windows.Application;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using JiyuBox.Core;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace JiyuBox;

public partial class MainWindow : Window
{
    private const int HotkeyWindowize = 0x4A01;
    private const int HotkeyBlack = 0x4A02;
    private const int HotkeySuspend = 0x4A03;

    private readonly Logger _log = new();
    private readonly WindowService _windows = new();
    private readonly ProcessService _process = new();
    private readonly InputUnlockService _input = new();
    private readonly ObservableCollection<string> _logLines = new();

    private Config _config = new();
    private AdapterProfile _adapter = AdapterProfile.Jiyu2021();
    private Probe _probe;
    private ProbeResult? _last;
    private DispatcherTimer? _statusTimer;
    private DispatcherTimer? _watchTimer;
    private DispatcherTimer? _topTimer;
    private DispatcherTimer? _suspendGuardTimer;
    private WinForms.NotifyIcon? _tray;
    private HwndSource? _source;
    private bool _reallyExit;
    private bool _suspended;
    private bool _forceExit;

    public MainWindow()
    {
        InitializeComponent();

        _config = Config.Load();
        _adapter = AdapterProfile.LoadOrCreate(Config.AdapterPath, _config.Preset);
        _probe = new Probe(_adapter);

        LogList.ItemsSource = _logLines;
        _log.Appended += line => Dispatcher.BeginInvoke(() =>
        {
            _logLines.Add(line);
            while (_logLines.Count > 400) _logLines.RemoveAt(0);
            if (LogList.Items.Count > 0) LogList.ScrollIntoView(LogList.Items[LogList.Items.Count - 1]);
        });

        SubtitleText.Text = $"PS工具箱 {Assembly.GetExecutingAssembly().GetName().Version?.ToString(3)} · 图像处理辅助工具";
        LogPathText.Text = _log.LogFile;
        ElevationText.Text = _process.IsElevated
            ? "已提权 · 可冻结系统进程"
            : "未提权 · 冻结目标可能失败（请右键以管理员身份运行）";

        _log.Info($"启动，模式：{_adapter.Name}");
        LogList.ItemsSource = _logLines;

        Loaded += OnLoaded;
        SourceInitialized += OnSourceInitialized;
        Closing += OnClosing;
        Closed += (_, _) => { Cleanup(); if (_reallyExit) Application.Current.Shutdown(); };
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        InitTray();

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
        _statusTimer.Tick += (_, _) => RefreshStatus();
        _statusTimer.Start();

        _topTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _topTimer.Tick += (_, _) => KeepOnTop();
        _topTimer.Start();

        _watchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _watchTimer.Tick += (_, _) => AutoWatch();
        _watchTimer.Start();

        // 挂起守护：极域的守护进程（MasterHelper / GATESRV 等）会把被挂起的主进程重新拉起来，
        // 所以挂起后每秒复查一次，发现新出现的极域进程立刻继续挂起。
        _suspendGuardTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _suspendGuardTimer.Tick += (_, _) => MaintainSuspend();
        _suspendGuardTimer.Start();

        Native.EnableDebugPrivilege();
        RefreshStatus();

        if (_config.StartMinimized)
        {
            Hide();
            _tray?.ShowBalloonTip(2000, "PS工具箱 已在后台运行", "双击托盘图标打开主界面", WinForms.ToolTipIcon.Info);
        }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var helper = new WindowInteropHelper(this);
        var hwnd = helper.Handle;
        _source = HwndSource.FromHwnd(hwnd);
        _source?.AddHook(WndProc);

        if (_config.ProtectFromCapture)
        {
            var ok = CaptureProtector.Apply(hwnd);
            _log.Info(ok ? "本窗口已对截屏隐身（WDA）" : "防截屏未生效（需要 Win10 2004+）");
        }

        NativeHotkeys.Register(hwnd);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_HOTKEY = 0x0312;
        if (msg == WM_HOTKEY)
        {
            switch (wParam.ToInt32())
            {
                case HotkeyWindowize: OnWindowize(this, new RoutedEventArgs()); handled = true; break;
                case HotkeyBlack: OnExitBlack(this, new RoutedEventArgs()); handled = true; break;
                case HotkeySuspend: OnToggleSuspend(this, new RoutedEventArgs()); handled = true; break;
            }
        }
        return IntPtr.Zero;
    }

    // ---------------- 状态 ----------------

    private void RefreshStatus()
    {
        try
        {
            _last = _probe.Scan();
        }
        catch (Exception ex)
        {
            _log.Error("探测失败：" + ex.Message);
            return;
        }

        AdapterValue.Text = _last.AdapterName;
        ProcValue.Text = _last.Running
            ? string.Join("  ", _last.Processes.Select(p => $"{p.Name}({p.Pid})"))
            : "未检测到";
        VersionValue.Text = string.IsNullOrWhiteSpace(_last.Version) ? "—" : _last.Version;
        BroadcastValue.Text = _last.BroadcastWindow is null ? "无" : "正在广播（全屏置顶）";
        BlackValue.Text = _last.BlackScreenWindow is null ? "无" : "检测到疑似黑屏窗口";
        SuspendValue.Text = !_last.Running
            ? "—"
            : _suspended
                ? $"已挂起（{_process.Suspended.Count} 个进程，守护中）"
                : "运行中";
        InputValue.Text = _input.StatusSummary;

        Paint(BroadcastValue, _last.BroadcastWindow is null ? "Muted" : "Warn");
        Paint(BlackValue, _last.BlackScreenWindow is null ? "Muted" : "Warn");
        Paint(SuspendValue, _suspended ? "Warn" : "Ok");
        Paint(InputValue, _input.Enabled ? "Ok" : "Muted");

        StatusText.Text = _last.Running ? "已连接" : "未检测到";
        StatusDot.Fill = Brush(_last.Running ? "Ok" : "Muted");
        StatusPill.BorderBrush = Brush(_last.Running ? "Ok" : "CardBorder");

        DetailValue.Text = _last.Windows.Count == 0
            ? _last.Summary
            : _last.Summary + "\n" + string.Join("\n", _last.Windows.Take(4).Select(w => "· " + w));

        BtnWindowize.IsEnabled = _last.BroadcastWindow is not null;
        BtnBlack.IsEnabled = _last.BlackScreenWindow is not null;
        BtnSuspend.IsEnabled = _last.Running || _suspended;
        BtnSuspend.Content = _suspended ? "解冻目标　Ctrl+Alt+P" : "冻结目标　Ctrl+Alt+P";
        BtnInput.Content = _input.Enabled ? "恢复输入锁" : "解除输入锁";
    }

    /// <summary>保持窗口在最上层：UIAccess 版才能真正压过极域的全屏广播窗口。</summary>
    private void KeepOnTop()
    {
        if (!_config.KeepTopmost || !IsVisible) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0,
            Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
    }

    private void AutoWatch()
    {
        if (_last?.BroadcastWindow is { } w && _windows.Managed.Contains(w.Hwnd))
        {
            if (_windows.EnsureWindowized(w.Hwnd, _config.WindowScale))
                _log.Info("检测到广播窗口被拉回全屏，已重新窗口化");
        }
    }

    /// <summary>守护：强制退出模式下持续结束复活的相关进程；冻结模式下保持相关进程挂起。</summary>
    private void MaintainSuspend()
    {
        if (_forceExit)
        {
            try
            {
                var procs = ProcessInventory.Find(_adapter);
                if (procs.Count == 0) return;
                var r = _process.TerminateAll(procs);
                _log.Info("[退出守护] 重新结束相关进程：" +
                          string.Join(", ", procs.Select(p => $"{p.Name}({p.Pid})")) +
                          (r.Success ? "" : "（" + r.Message + "）"));
            }
            catch (Exception ex)
            {
                _log.Warn("[退出守护] 扫描异常：" + ex.Message);
            }
            return;
        }

        if (!_suspended) return;
        try
        {
            var procs = ProcessInventory.Find(_adapter);
            var fresh = procs.Where(p => !_process.Suspended.Contains(p.Pid)).ToList();

            var revived = new List<PeerProcess>();
            foreach (var p in procs)
            {
                if (!_process.Suspended.Contains(p.Pid)) continue;
                if (ProcessService.IsProcessSuspended(p.Pid) == false) revived.Add(p);
            }

            if (revived.Count > 0)
            {
                _process.SuspendAll(revived);
                _log.Info("[冻结守护] 检测到被外部恢复的进程，已再次冻结：" +
                          string.Join(", ", revived.Select(p => $"{p.Name}({p.Pid})")));
            }

            if (fresh.Count == 0) return;

            var r = _process.SuspendAll(fresh);
            if (r.Success)
                _log.Info("[冻结守护] 发现新出现的相关进程，已继续冻结：" +
                          string.Join(", ", fresh.Select(p => $"{p.Name}({p.Pid})")));
            else
                _log.Warn("[冻结守护] 新进程冻结失败：" + r.Message + " " + r.Evidence);
        }
        catch (Exception ex)
        {
            _log.Warn("[冻结守护] 扫描异常：" + ex.Message);
        }
    }

    // ---------------- 动作 ----------------

    private void OnWindowize(object sender, RoutedEventArgs e)
    {
        var target = _last?.BroadcastWindow ?? _last?.Windows.FirstOrDefault(w => w.FullScreen);
        if (target is null)
        {
            _log.Warn("没有找到全屏广播窗口，可能当前未在广播状态");
            return;
        }

        var r = _windows.Windowize(target.Hwnd, _config.WindowScale);
        Report(r, $"窗口化广播 0x{target.Hwnd.ToInt64():X}");
        RefreshStatus();
    }

    private void OnExitBlack(object sender, RoutedEventArgs e)
    {
        var target = _last?.BlackScreenWindow;
        if (target is null)
        {
            _log.Warn("没有检测到黑屏窗口");
            return;
        }

        var r = _windows.ExitBlackScreen(target.Hwnd);
        Report(r, $"退出黑屏 0x{target.Hwnd.ToInt64():X}");
        RefreshStatus();
    }

    private void OnToggleInput(object sender, RoutedEventArgs e)
    {
        if (_input.Enabled)
        {
            var r = _input.Disable();
            Report(r, "停止解除键鼠锁");
        }
        else
        {
            var r = _input.Enable();
            Report(r, "解除键鼠锁");
        }
        RefreshStatus();
    }

    private void OnToggleSuspend(object sender, RoutedEventArgs e)
    {
        if (_suspended)
        {
            var r = _process.ResumeAll();
            Report(r, "解冻目标");
            if (r.Success) _suspended = false;
        }
        else
        {
            // 重新做一次完整发现：按名字 + 安装目录 + 厂商三层判定，
            // 把 MasterHelper / GATESRV 等守护进程一并挂起，否则主进程会被重新拉起。
            var procs = ProcessInventory.Find(_adapter);
            if (procs.Count == 0)
            {
                _log.Warn("没有可冻结的相关进程");
                return;
            }

            var r = _process.SuspendAll(procs);
            Report(r, "冻结目标");
            if (r.Success)
            {
                _suspended = true;
                _log.Info("[冻结守护] 已开启：每秒复查，新出现或被恢复的相关进程会再次冻结");

                // 冻结后画面还停在最后一帧，顺手把广播窗口窗口化，桌面才能直接操作
                var bw = _last?.BroadcastWindow;
                if (bw is not null && Native.IsWindow(bw.Hwnd))
                {
                    var wr = _windows.Windowize(bw.Hwnd, _config.WindowScale);
                    if (wr.Success) _log.Info("已将冻结的广播窗口窗口化，桌面可直接操作");
                }
            }
        }
        RefreshStatus();
    }

    private void OnForceExit(object sender, RoutedEventArgs e)
    {
        if (_forceExit)
        {
            _forceExit = false;
            BtnForceExit.Content = "强制退出目标";
            _log.Info("[退出守护] 已停止：相关进程可以重新启动");
            return;
        }

        // 结束前先解冻，避免挂起计数残留
        if (_suspended)
        {
            _process.ResumeAll();
            _suspended = false;
        }

        var procs = ProcessInventory.Find(_adapter);
        if (procs.Count == 0)
        {
            _log.Warn("没有可结束的相关进程");
            return;
        }

        var r = _process.TerminateAll(procs);
        Report(r, "强制退出目标");
        if (r.Success)
        {
            _forceExit = true;
            BtnForceExit.Content = "停止退出守护";
            _log.Info("[退出守护] 已开启：每秒复查，重新出现的相关进程会被再次结束");
        }
        RefreshStatus();
    }

    // ---------------- 同学机（局域网 UDP） ----------------

    private int Port()
    {
        return int.TryParse(PortBox.Text.Trim(), out var p) && p > 0 && p <= 65535
            ? p
            : ClassmateService.DefaultPort;
    }

    private void RunUdp(Func<ActionOutcome> action, string what)
    {
        try
        {
            Report(action(), what);
        }
        catch (Exception ex)
        {
            _log.Warn($"{what} 异常：{ex.Message}");
        }
    }

    private void OnSendMessage(object sender, RoutedEventArgs e)
    {
        var text = PayloadBox.Text;
        RunUdp(() => ClassmateService.SendMessage(TargetBox.Text, Port(), text), "同学机·发消息");
    }

    private void OnExecCommand(object sender, RoutedEventArgs e)
    {
        var text = PayloadBox.Text;
        RunUdp(() => ClassmateService.ExecuteCommand(TargetBox.Text, Port(), text), "同学机·执行命令");
    }

    private void OnShutdown(object sender, RoutedEventArgs e)
        => RunUdp(() => ClassmateService.Shutdown(TargetBox.Text, Port()), "同学机·关机");

    private void OnReboot(object sender, RoutedEventArgs e)
        => RunUdp(() => ClassmateService.Reboot(TargetBox.Text, Port()), "同学机·重启");

    private void OnRestore(object sender, RoutedEventArgs e)
    {
        var w = _windows.RestoreAll();
        var p = _process.ResumeAll();
        var i = _input.Disable();
        _suspended = false;
        _forceExit = false;
        if (BtnForceExit is not null) BtnForceExit.Content = "强制退出目标";

        Report(w, "还原窗口");
        Report(p, "恢复进程");
        Report(i, "关闭键鼠锁解除");
        RefreshStatus();
    }

    private void OnRefresh(object sender, RoutedEventArgs e)
    {
        RefreshStatus();
        _log.Info("手动刷新状态");
    }

    private void Report(ActionOutcome r, string what)
    {
        var line = $"{what} → {r.Message}" + (string.IsNullOrEmpty(r.Evidence) ? "" : $"　（{r.Evidence}）");
        if (r.Success) _log.Info(line); else _log.Warn(line);
    }

    private void OnOpenLogFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_log.LogFile}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _log.Warn("打开日志目录失败：" + ex.Message);
        }
    }

    // ---------------- 托盘 / 生命周期 ----------------

    private void InitTray()
    {
        _tray = new WinForms.NotifyIcon
        {
            Icon = Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? Drawing.SystemIcons.Application,
            Text = "PS工具箱",
            Visible = true
        };
        _tray.DoubleClick += (_, _) => ShowFromTray();

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("打开主界面", null, (_, _) => ShowFromTray());
        menu.Items.Add("全部还原", null, (_, _) => Dispatcher.Invoke(() => OnRestore(this, new RoutedEventArgs())));
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => Dispatcher.Invoke(ExitApp));
        _tray.ContextMenuStrip = menu;
    }

    private void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
        KeepOnTop();
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_reallyExit) return;
        e.Cancel = true;
        Hide();
        _tray?.ShowBalloonTip(1500, "PS工具箱 仍在运行", "窗口化/挂起状态保持中，双击托盘图标可恢复界面", WinForms.ToolTipIcon.Info);
    }

    private void ExitApp()
    {
        _reallyExit = true;
        Close();
    }

    private void Cleanup()
    {
        try
        {
            _statusTimer?.Stop();
            _topTimer?.Stop();
            _watchTimer?.Stop();
            _suspendGuardTimer?.Stop();
            _windows.RestoreAll();
            _process.ResumeAll();
            _input.Dispose();
            if (_source is not null) _source.RemoveHook(WndProc);
            if (_source is not null) NativeHotkeys.Unregister(_source.Handle);
            if (_tray is not null) { _tray.Visible = false; _tray.Dispose(); }
            _log.Info("已退出，窗口与进程状态已还原");
        }
        catch
        {
            // 退出路径不抛异常
        }
    }

    // ---------------- 小工具 ----------------

    private void Paint(System.Windows.Controls.TextBlock block, string tone)
    {
        block.Foreground = tone switch
        {
            "Ok" => Brush("Ok"),
            "Warn" => Brush("Warn"),
            "Bad" => Brush("Bad"),
            _ => Brush("Muted")
        };
    }

    private static SolidColorBrush Brush(string key) =>
        (SolidColorBrush)System.Windows.Application.Current.Resources[key + "Brush"];

    private sealed class Config
    {
        public string Preset { get; set; } = "2021";     // 2016 | 2021
        public double WindowScale { get; set; } = 0.7;
        public bool AutoWatch { get; set; } = true;
        public bool StartMinimized { get; set; }
        public bool ProtectFromCapture { get; set; } = true;
        public bool KeepTopmost { get; set; } = true;

        public static string Dir => AppContext.BaseDirectory;
        public static string PathFile => System.IO.Path.Combine(Dir, "config.json");
        public static string AdapterPath => System.IO.Path.Combine(Dir, "adapter.json");

        public static Config Load()
        {
            try
            {
                if (File.Exists(PathFile))
                {
                    var cfg = JsonSerializer.Deserialize<Config>(File.ReadAllText(PathFile));
                    if (cfg is not null) return cfg;
                }
            }
            catch { /* 用默认值 */ }

            var def = new Config();
            try { File.WriteAllText(PathFile, JsonSerializer.Serialize(def, new JsonSerializerOptions { WriteIndented = true })); }
            catch { /* 只读目录忽略 */ }
            return def;
        }
    }
}

/// <summary>全局热键（挂在主窗口句柄上）。</summary>
internal static class NativeHotkeys
{
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;

    public static void Register(IntPtr hwnd)
    {
        Native.RegisterHotKey(hwnd, 0x4A01, MOD_CONTROL | MOD_ALT, 0x57); // Ctrl+Alt+W
        Native.RegisterHotKey(hwnd, 0x4A02, MOD_CONTROL | MOD_ALT, 0x42); // Ctrl+Alt+B
        Native.RegisterHotKey(hwnd, 0x4A03, MOD_CONTROL | MOD_ALT, 0x50); // Ctrl+Alt+P
    }

    public static void Unregister(IntPtr hwnd)
    {
        Native.UnregisterHotKey(hwnd, 0x4A01);
        Native.UnregisterHotKey(hwnd, 0x4A02);
        Native.UnregisterHotKey(hwnd, 0x4A03);
    }
}
