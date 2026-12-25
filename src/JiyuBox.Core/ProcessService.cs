using System.Diagnostics;
using System.Runtime.InteropServices;

namespace JiyuBox.Core;

/// <summary>
/// 进程动作层：只做挂起 / 恢复，永不结束进程。
/// 挂起用 NtSuspendProcess（对应任务管理器的“挂起”），失败时退化为逐线程 SuspendThread。
/// 恢复时按“当前还活着的 PID”处理，PID 已消失的自动丢弃，不再报错。
/// </summary>
public sealed class ProcessService
{
    private readonly HashSet<uint> _suspended = new();
    private readonly Dictionary<uint, string> _names = new();

    public IReadOnlyCollection<uint> Suspended => _suspended;

    public bool IsElevated
    {
        get
        {
            try
            {
                using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                var principal = new System.Security.Principal.WindowsPrincipal(identity);
                return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>挂起一批已发现的极域进程，日志里带上进程名便于排查。</summary>
    public ActionOutcome SuspendAll(IEnumerable<PeerProcess> processes)
    {
        Native.EnableDebugPrivilege();
        var ok = new List<string>();
        var fail = new List<string>();

        foreach (var p in processes.GroupBy(x => x.Pid).Select(g => g.First()))
        {
            var r = Suspend(p.Pid);
            if (r.Success)
            {
                _names[p.Pid] = p.Name;
                ok.Add($"{p.Name}({p.Pid})");
            }
            else
            {
                fail.Add($"{p.Name}({p.Pid}): {r.Message}");
            }
        }

        if (ok.Count == 0)
            return ActionOutcome.Fail($"挂起成功 0，失败 {fail.Count}", string.Join("; ", fail));

        return fail.Count == 0
            ? ActionOutcome.Ok($"已挂起 {ok.Count} 个进程", string.Join(", ", ok))
            : ActionOutcome.Ok($"已挂起 {ok.Count} 个，失败 {fail.Count}", string.Join(", ", ok) + " | 失败: " + string.Join("; ", fail));
    }

    public ActionOutcome SuspendAll(IEnumerable<uint> pids)
    {
        Native.EnableDebugPrivilege();
        var ok = new List<uint>();
        var fail = new List<string>();

        foreach (var pid in pids.Distinct())
        {
            var r = Suspend(pid);
            if (r.Success) ok.Add(pid); else fail.Add($"{pid}: {r.Message}");
        }

        return fail.Count == 0 && ok.Count > 0
            ? ActionOutcome.Ok($"已挂起 {ok.Count} 个进程", string.Join(", ", ok))
            : ActionOutcome.Fail($"挂起成功 {ok.Count}，失败 {fail.Count}", string.Join("; ", fail));
    }

    public ActionOutcome Suspend(uint pid)
    {
        if (pid == 0) return ActionOutcome.Fail("无效 PID");

        var h = Native.OpenProcess(Native.PROCESS_SUSPEND_RESUME, false, pid);
        if (h == IntPtr.Zero)
            return ActionOutcome.Fail("OpenProcess 失败（需要管理员权限）",
                $"pid={pid}, Win32={Marshal.GetLastWin32Error()}");

        try
        {
            var status = Native.NtSuspendProcess(h);
            if (status == 0)
            {
                _suspended.Add(pid);
                return ActionOutcome.Ok($"已挂起 pid {pid}", $"NTSTATUS=0x{status:X8}");
            }

            // 退化方案：逐线程 SuspendThread
            if (SuspendThreadsFallback(pid, out var fallbackError))
            {
                _suspended.Add(pid);
                return ActionOutcome.Ok($"已挂起 pid {pid}（逐线程）", $"NTSTATUS=0x{status:X8}; fallback ok");
            }

            return ActionOutcome.Fail($"NtSuspendProcess 返回 0x{status:X8}",
                $"pid={pid}; 逐线程也失败: {fallbackError}");
        }
        finally
        {
            Native.CloseHandle(h);
        }
    }

    private static bool SuspendThreadsFallback(uint pid, out string error)
    {
        return ThreadsOp(pid, true, out error);
    }

    private static bool ResumeThreadsFallback(uint pid, out string error)
    {
        return ThreadsOp(pid, false, out error);
    }

    private static bool ThreadsOp(uint pid, bool suspend, out string error)
    {
        error = "";
        var snap = Native.CreateToolhelp32Snapshot(Native.TH32CS_SNAPTHREAD, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1))
        {
            error = "CreateToolhelp32Snapshot 失败";
            return false;
        }

        var count = 0;
        try
        {
            var te = new Native.THREADENTRY32
            {
                dwSize = (uint)Marshal.SizeOf<Native.THREADENTRY32>()
            };
            if (Native.Thread32First(snap, ref te))
            {
                do
                {
                    if (te.th32OwnerProcessID != pid) continue;
                    var h = Native.OpenThread(Native.THREAD_SUSPEND_RESUME, false, te.th32ThreadID);
                    if (h == IntPtr.Zero)
                    {
                        error = $"OpenThread {te.th32ThreadID} 失败 Win32={Marshal.GetLastWin32Error()}";
                        continue;
                    }
                    try
                    {
                        if (suspend)
                        {
                            if (Native.SuspendThread(h) != 0xFFFFFFFF) count++;
                        }
                        else
                        {
                            if (Native.ResumeThread(h) != 0xFFFFFFFF) count++;
                        }
                    }
                    finally
                    {
                        Native.CloseHandle(h);
                    }
                } while (Native.Thread32Next(snap, ref te));
            }
        }
        finally
        {
            Native.CloseHandle(snap);
        }

        return count > 0;
    }

    public ActionOutcome ResumeAll()
    {
        Native.EnableDebugPrivilege();

        if (_suspended.Count == 0)
            return ActionOutcome.Ok("没有处于挂起状态的进程", "");

        var ok = 0;
        var gone = 0;
        var fail = new List<string>();

        foreach (var pid in _suspended.ToList())
        {
            if (!Alive(pid))
            {
                _suspended.Remove(pid);
                _names.Remove(pid);
                gone++;
                continue;
            }

            var r = Resume(pid);
            if (r.Success)
            {
                ok++;
                _names.Remove(pid);
            }
            else
            {
                fail.Add($"{NameOf(pid)}: {r.Message} {r.Evidence}");
            }
        }

        if (fail.Count == 0)
        {
            var extra = gone > 0 ? $"（{gone} 个进程已自行退出，无需恢复）" : "";
            return ActionOutcome.Ok($"已恢复 {ok} 个进程{extra}", "");
        }

        return ActionOutcome.Fail($"恢复成功 {ok}，失败 {fail.Count}",
            string.Join("; ", fail) + (gone > 0 ? $"; 另有 {gone} 个已退出" : ""));
    }

    public ActionOutcome Resume(uint pid)
    {
        var h = Native.OpenProcess(Native.PROCESS_SUSPEND_RESUME, false, pid);
        if (h == IntPtr.Zero)
            return ActionOutcome.Fail("OpenProcess 失败",
                $"pid={pid}, Win32={Marshal.GetLastWin32Error()}");

        try
        {
            var status = Native.NtResumeProcess(h);
            if (status == 0)
            {
                _suspended.Remove(pid);
                return ActionOutcome.Ok($"已恢复 pid {pid}", "");
            }

            if (ResumeThreadsFallback(pid, out var fallbackError))
            {
                _suspended.Remove(pid);
                return ActionOutcome.Ok($"已恢复 pid {pid}（逐线程）", $"NTSTATUS=0x{status:X8}; fallback ok");
            }

            return ActionOutcome.Fail($"NtResumeProcess 返回 0x{status:X8}",
                $"pid={pid}; 逐线程也失败: {fallbackError}");
        }
        finally
        {
            Native.CloseHandle(h);
        }
    }

    private string NameOf(uint pid) =>
        _names.TryGetValue(pid, out var n) ? $"{n}({pid})" : $"pid {pid}";

    /// <summary>
    /// 进程是否还处于挂起状态：看它所有线程的挂起计数是否都 &gt; 0。
    /// 返回 null 表示无法判断（例如线程已被回收/权限不足）。
    /// </summary>
    public static bool? IsProcessSuspended(uint pid)
    {
        var snap = Native.CreateToolhelp32Snapshot(Native.TH32CS_SNAPTHREAD, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return null;

        try
        {
            var te = new Native.THREADENTRY32
            {
                dwSize = (uint)Marshal.SizeOf<Native.THREADENTRY32>()
            };
            var total = 0;
            var queried = 0;
            var suspended = 0;

            if (Native.Thread32First(snap, ref te))
            {
                do
                {
                    if (te.th32OwnerProcessID != pid) continue;
                    total++;

                    var h = Native.OpenThread(Native.THREAD_QUERY_LIMITED_INFORMATION, false, te.th32ThreadID);
                    if (h == IntPtr.Zero) continue;
                    try
                    {
                        var st = Native.NtQueryInformationThread(h, Native.ThreadSuspendCount, out var count, 4, out _);
                        if (st == 0)
                        {
                            queried++;
                            if (count > 0) suspended++;
                        }
                    }
                    finally
                    {
                        Native.CloseHandle(h);
                    }
                } while (Native.Thread32Next(snap, ref te));
            }

            if (total == 0 || queried == 0) return null;

            // 只有“所有线程的挂起计数都为 0”才判定为被恢复；
            // 部分线程还有挂起计数时仍视为挂起，避免重复 NtSuspendProcess 把挂起计数叠加起来。
            return suspended > 0;
        }
        finally
        {
            Native.CloseHandle(snap);
        }
    }

    // ---------------- 强制退出（结束进程） ----------------

    /// <summary>强制结束一批相关进程（TerminateProcess；失败退化为逐线程 TerminateThread）。</summary>
    public ActionOutcome TerminateAll(IEnumerable<PeerProcess> processes)
    {
        Native.EnableDebugPrivilege();
        var ok = new List<string>();
        var fail = new List<string>();

        foreach (var p in processes.GroupBy(x => x.Pid).Select(g => g.First()))
        {
            var r = Terminate(p.Pid);
            if (r.Success) ok.Add($"{p.Name}({p.Pid})");
            else fail.Add($"{p.Name}({p.Pid}): {r.Message}");
        }

        if (ok.Count == 0)
            return ActionOutcome.Fail($"结束 0 个（失败 {fail.Count}）", string.Join("; ", fail));

        return fail.Count == 0
            ? ActionOutcome.Ok($"已结束 {ok.Count} 个进程", string.Join(", ", ok))
            : ActionOutcome.Ok($"已结束 {ok.Count} 个，失败 {fail.Count}", string.Join(", ", ok) + " | 失败: " + string.Join("; ", fail));
    }

    public ActionOutcome Terminate(uint pid)
    {
        if (pid == 0) return ActionOutcome.Fail("无效 PID");

        var lastErr = 0;
        var h = Native.OpenProcess(Native.PROCESS_TERMINATE, false, pid);
        if (h != IntPtr.Zero)
        {
            try
            {
                if (Native.TerminateProcess(h, 1))
                {
                    _suspended.Remove(pid);
                    _names.Remove(pid);
                    return ActionOutcome.Ok($"已结束 pid {pid}", "TerminateProcess");
                }
                lastErr = Marshal.GetLastWin32Error();
            }
            finally
            {
                Native.CloseHandle(h);
            }
        }
        else
        {
            lastErr = Marshal.GetLastWin32Error();
        }

        if (KillThreadsFallback(pid, out var threadErr))
        {
            _suspended.Remove(pid);
            _names.Remove(pid);
            return ActionOutcome.Ok($"已结束 pid {pid}（逐线程）", "TerminateThread");
        }

        return ActionOutcome.Fail("结束失败", $"pid={pid}, Win32={lastErr}; {threadErr}");
    }

    private static bool KillThreadsFallback(uint pid, out string error)
    {
        error = "";
        var snap = Native.CreateToolhelp32Snapshot(Native.TH32CS_SNAPTHREAD, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1))
        {
            error = "CreateToolhelp32Snapshot 失败";
            return false;
        }

        var count = 0;
        try
        {
            var te = new Native.THREADENTRY32
            {
                dwSize = (uint)Marshal.SizeOf<Native.THREADENTRY32>()
            };
            if (Native.Thread32First(snap, ref te))
            {
                do
                {
                    if (te.th32OwnerProcessID != pid) continue;
                    var h = Native.OpenThread(Native.THREAD_TERMINATE, false, te.th32ThreadID);
                    if (h == IntPtr.Zero)
                    {
                        error = $"OpenThread {te.th32ThreadID} 失败 Win32={Marshal.GetLastWin32Error()}";
                        continue;
                    }
                    try
                    {
                        if (Native.TerminateThread(h, 0)) count++;
                    }
                    finally
                    {
                        Native.CloseHandle(h);
                    }
                } while (Native.Thread32Next(snap, ref te));
            }
        }
        finally
        {
            Native.CloseHandle(snap);
        }

        return count > 0;
    }

    /// <summary>进程是否还活着（用于状态刷新）。</summary>
    public static bool Alive(uint pid)
    {
        try
        {
            using var p = Process.GetProcessById((int)pid);
            return !p.HasExited;
        }
        catch
        {
            return false;
        }
    }
}
