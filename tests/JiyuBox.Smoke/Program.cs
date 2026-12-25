using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using JiyuBox.Core;
using WinForms = System.Windows.Forms;

namespace JiyuBox.Smoke;

/// <summary>
/// 冒烟测试：不需要装极域、不需要管理员，验证 Core 的窗口/进程动作真的生效。
/// 做法：本进程开一个“假广播窗口”（全屏 + 置顶 + 无边框），然后走正式代码去窗口化它。
/// </summary>
internal static class Program
{
    private static readonly List<string> Results = new();
    private static int _failed;

    [STAThread]
    private static int Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        WinForms.Application.EnableVisualStyles();

        var form = new WinForms.Form
        {
            Text = "FakeBroadcast",
            FormBorderStyle = WinForms.FormBorderStyle.None,
            TopMost = true,
            ShowInTaskbar = false,
            WindowState = WinForms.FormWindowState.Maximized,
            BackColor = System.Drawing.Color.Black
        };

        form.Shown += (_, _) =>
        {
            try
            {
                RunTests(form);
            }
            catch (Exception ex)
            {
                Fail("未捕获异常：" + ex);
            }
            finally
            {
                form.Close();
            }
        };

        WinForms.Application.Run(form);

        Console.WriteLine();
        Console.WriteLine("================ 冒烟测试结果 ================");
        foreach (var line in Results) Console.WriteLine(line);
        Console.WriteLine(_failed == 0 ? "全部通过" : $"失败 {_failed} 项");
        return _failed == 0 ? 0 : 1;
    }

    private static void RunTests(WinForms.Form form)
    {
        var hwnd = form.Handle;
        var pid = (uint)Environment.ProcessId;

        // 1. 描述窗口
        var info = Probe.Describe(hwnd, pid);
        Check("Describe 能识别全屏置顶窗口",
            info is not null && info.FullScreen && info.Topmost && !info.Captioned,
            info?.ToString() ?? "null");

        // 2. 窗口化
        var windows = new WindowService();
        var r1 = windows.Windowize(hwnd);
        var after = Probe.Describe(hwnd, pid);
        Check("Windowize 成功返回", r1.Success, r1.Message + " " + r1.Evidence);
        Check("窗口化后带有标题栏", after is not null && after.Captioned,
            $"style=0x{after?.Style:X8}");
        Check("窗口化后不再是置顶", after is not null && !after.Topmost,
            $"ex=0x{after?.ExStyle:X8}");
        Check("窗口化后不再是全屏", after is not null && !after.FullScreen,
            $"{after?.Width}x{after?.Height}");

        // 3. 还原
        var r2 = windows.RestoreAll();
        var restored = Probe.Describe(hwnd, pid);
        Check("RestoreAll 成功返回", r2.Success, r2.Message);
        Check("还原后恢复全屏置顶",
            restored is not null && restored.Topmost && restored.FullScreen,
            restored?.ToString() ?? "null");

        // 4. 挂起 / 恢复（用一个无害的 cmd 进程当靶子）
        var proc = new ProcessService();
        using var victim = Process.Start(new ProcessStartInfo("cmd.exe", "/c timeout /t 30 /nobreak >nul")
        {
            CreateNoWindow = true,
            UseShellExecute = false
        });
        if (victim is null)
        {
            Fail("无法启动测试进程");
        }
        else
        {
            Thread.Sleep(300);
            var s = proc.Suspend((uint)victim.Id);
            Check("NtSuspendProcess 返回成功", s.Success, s.Message + " " + s.Evidence);

            var alive = !victim.HasExited;
            Check("挂起后进程仍在（不是被杀）", alive, $"HasExited={victim.HasExited}");

            var suspendedState = ProcessService.IsProcessSuspended((uint)victim.Id);
            Check("挂起状态可核验（线程挂起计数）", suspendedState == true, $"IsProcessSuspended={suspendedState}");

            var rr = proc.Resume((uint)victim.Id);
            Check("NtResumeProcess 返回成功", rr.Success, rr.Message);

            var resumedState = ProcessService.IsProcessSuspended((uint)victim.Id);
            Check("恢复后状态可核验", resumedState == false, $"IsProcessSuspended={resumedState}");

            try { victim.Kill(); } catch { /* 已退出 */ }
        }

        // 4b. 强制退出：结束进程
        using var victim2 = Process.Start(new ProcessStartInfo("cmd.exe", "/c timeout /t 30 /nobreak >nul")
        {
            CreateNoWindow = true,
            UseShellExecute = false
        });
        if (victim2 is not null)
        {
            Thread.Sleep(300);
            var term = proc.Terminate((uint)victim2.Id);
            Thread.Sleep(250);
            Check("强制退出：Terminate 返回成功", term.Success, term.Message + " " + term.Evidence);
            Check("强制退出：进程已结束", victim2.HasExited, $"HasExited={victim2.HasExited}");
        }
        // 5. 键鼠锁解除：验证钩子循环真的在跑（驱动是否可用取决于真机）
        using var input = new InputUnlockService();
        var i1 = input.Enable();
        Thread.Sleep(450);
        var kb = input.KeyboardHookCycles;
        var ms = input.MouseHookCycles;
        var i2 = input.Disable();
        Check("InputUnlock 可开关", i1.Success && i2.Success && !input.Enabled,
            i1.Message + " / " + i2.Message);
        Check("键盘钩子循环运行", kb > 0, $"cycles={kb}");
        Check("鼠标钩子循环运行", ms > 0, $"cycles={ms}");
        Check("驱动探测结果可读取", !string.IsNullOrEmpty(input.DriverMessage), input.DriverMessage);

        // 6. 适配档与探测（本机没装极域，应当正常返回“未检测到”而不是抛异常）
        var probe = new Probe(AdapterProfile.Jiyu2021());
        var scan = probe.Scan();
        Check("Probe 在未安装环境下不抛异常", scan is not null, scan.Summary);

        // 7. 进程发现：同名（StudentMain.exe）+ 同目录（FakeHelper.exe）三层判定
        var tmpDir = Path.Combine(Path.GetTempPath(), "jiyubox_disc_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        Process? pMain = null, pHelper = null;
        try
        {
            var cmdSrc = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            var mainPath = Path.Combine(tmpDir, "StudentMain.exe");
            var helperPath = Path.Combine(tmpDir, "FakeHelper.exe");
            File.Copy(cmdSrc, mainPath);
            File.Copy(cmdSrc, helperPath);

            pMain = Process.Start(new ProcessStartInfo(mainPath, "/c timeout /t 20 >nul")
            { CreateNoWindow = true, UseShellExecute = false });
            pHelper = Process.Start(new ProcessStartInfo(helperPath, "/c timeout /t 20 >nul")
            { CreateNoWindow = true, UseShellExecute = false });
            Thread.Sleep(600);

            var found = ProcessInventory.Find(AdapterProfile.Jiyu2021());
            var ids = found.Select(f => f.Pid).ToHashSet();
            Check("发现同名进程 StudentMain.exe",
                pMain is not null && ids.Contains((uint)pMain.Id),
                $"pid={pMain?.Id}, 已发现 {found.Count} 个");
            Check("发现同目录进程 FakeHelper.exe（守护进程同目录判定）",
                pHelper is not null && ids.Contains((uint)pHelper.Id),
                $"pid={pHelper?.Id}");
        }
        catch (Exception ex)
        {
            Fail("进程发现测试异常：" + ex.Message);
        }
        finally
        {
            try { pMain?.Kill(true); } catch { }
            try { pHelper?.Kill(true); } catch { }
            try { Directory.Delete(tmpDir, true); } catch { }
        }

        // 8. 同学机 UDP：目标解析、包结构、本机回环收发
        var one = ClassmateService.ExpandTargets("192.168.1.10");
        Check("目标解析：单个 IP", one.Count == 1 && one[0] == "192.168.1.10", string.Join(",", one));
        var range = ClassmateService.ExpandTargets("192.168.1.10-12");
        Check("目标解析：末段范围", range.Count == 3 && range[0] == "192.168.1.10" && range[2] == "192.168.1.12", string.Join(",", range));
        var cidr = ClassmateService.ExpandTargets("192.168.1.0/24");
        Check("目标解析：/24", cidr.Count == 254 && cidr[0] == "192.168.1.1" && cidr[^1] == "192.168.1.254", $"count={cidr.Count}");

        var msgPacket = ClassmateService.BuildMessage("你好ABC");
        var msgBack = System.Text.Encoding.Unicode.GetString(msgPacket, 56, 10);
        Check("消息包：DMOC 头 + UTF-16 内容", msgPacket[0] == (byte)'D' && msgPacket[1] == (byte)'M' && msgBack == "你好ABC", msgBack);
        Check("消息包：长度字段 = 总长-28", BitConverter.ToInt32(msgPacket, 8) == msgPacket.Length - 28, $"{BitConverter.ToInt32(msgPacket, 8)} vs {msgPacket.Length - 28}");

        var cmdPacket = ClassmateService.BuildCommand("whoami");
        var cmdBack = System.Text.Encoding.Unicode.GetString(cmdPacket, 578, 12);
        Check("命令包：命令写入 578 偏移", cmdBack == "whoami", cmdBack);

        try
        {
            using var listener = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var port = ((IPEndPoint)listener.Client.LocalEndPoint!).Port;
            var sr = ClassmateService.Shutdown("127.0.0.1", port);
            listener.Client.ReceiveTimeout = 2000;
            var remote = new IPEndPoint(IPAddress.Any, 0);
            var data = listener.Receive(ref remote);
            Check("关机包回环收发", sr.Success && data.SequenceEqual(ClassmatePayloads.Shutdown), $"len={data.Length}, success={sr.Success}");
        }
        catch (Exception ex)
        {
            Fail("UDP 回环测试异常：" + ex.Message);
        }
    }

    private static void Check(string name, bool ok, string detail)
    {
        if (!ok) _failed++;
        Results.Add($"{(ok ? "PASS" : "FAIL")}  {name}　{detail}");
    }

    private static void Fail(string message)
    {
        _failed++;
        Results.Add("FAIL  " + message);
    }
}
