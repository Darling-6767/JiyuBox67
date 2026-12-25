using System.Diagnostics;
using System.Text;

namespace JiyuBox.Core;

/// <summary>
/// 极域进程发现。只靠进程名会漏掉守护进程 / 服务（MasterHelper.exe、GATESRV.exe 等），
/// 这里用三层判定：①进程名 ②安装目录 ③文件版本信息里的厂商。
/// 漏掉守护进程正是“挂起后又被拉起来 / 挂起没用”的常见原因。
/// </summary>
public static class ProcessInventory
{
    private static readonly string[] KnownNames =
    {
        "StudentMain.exe", "StudentDisplay.exe", "StudentNotify.exe", "Student.exe",
        "StudentService.exe", "StudentHelper.exe", "MasterHelper.exe", "GATESRV.exe",
        "TopSrv.exe", "TopSrv64.exe", "Mythware.exe"
    };

    private static readonly string[] PathKeywords =
    {
        "mythware", "topdomain", "极域", "e-learning class", "classroom management"
    };

    private static readonly string[] VendorKeywords =
    {
        "mythware", "topdomain", "极域", "e-learning class", "classroom management"
    };

    private static readonly Dictionary<string, bool> VendorCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>返回所有和极域相关的进程（按 PID 去重）。</summary>
    public static List<PeerProcess> Find(AdapterProfile adapter)
    {
        Native.EnableDebugPrivilege();

        var snapshots = new List<(uint Pid, string ExeName, string? Path)>();
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                var pid = (uint)p.Id;
                snapshots.Add((pid, p.ProcessName + ".exe", TryGetPath(pid)));
            }
            catch
            {
                // 进程可能已退出
            }
            finally
            {
                p.Dispose();
            }
        }

        var wanted = new HashSet<string>(adapter.ProcessNames, StringComparer.OrdinalIgnoreCase);
        foreach (var n in KnownNames) wanted.Add(n);

        // 种子进程：名字匹配
        var seeds = snapshots.Where(s => MatchesName(s.ExeName, wanted)).ToList();

        // 安装目录（以及带厂商关键词的上一级目录）
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in seeds)
        {
            var dir = DirOf(s.Path);
            if (dir is null) continue;
            dirs.Add(dir);
            var parent = DirOf(dir);
            if (parent is not null && PathKeywords.Any(k => parent.Contains(k, StringComparison.OrdinalIgnoreCase)))
                dirs.Add(parent);
        }

        var result = new List<PeerProcess>();
        foreach (var s in snapshots)
        {
            var include = MatchesName(s.ExeName, wanted)
                          || (s.Path is not null && dirs.Any(d => IsUnder(s.Path, d)))
                          || (s.Path is not null && IsMythwareVendor(s.Path));
            if (!include) continue;

            result.Add(new PeerProcess(s.Pid, s.ExeName, s.Path, TryVersion(s.Path), true));
        }

        return result
            .GroupBy(p => p.Pid)
            .Select(g => g.First())
            .OrderBy(p => p.Pid)
            .ToList();
    }

    private static bool MatchesName(string exeName, HashSet<string> wanted)
    {
        if (wanted.Contains(exeName)) return true;
        var bare = exeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? exeName[..^4]
            : exeName;
        return wanted.Contains(bare);
    }

    private static bool IsUnder(string path, string dir)
    {
        var prefix = dir.EndsWith('\\') ? dir : dir + "\\";
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static string? DirOf(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        try { return Path.GetDirectoryName(path); }
        catch { return null; }
    }

    private static bool IsMythwareVendor(string path)
    {
        lock (VendorCache)
        {
            if (VendorCache.TryGetValue(path, out var cached)) return cached;
        }

        var hit = false;
        try
        {
            var vi = FileVersionInfo.GetVersionInfo(path);
            var blob = $"{vi.CompanyName} {vi.ProductName} {vi.FileDescription} {vi.LegalCopyright}";
            hit = VendorKeywords.Any(k => blob.Contains(k, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            // 读不到版本信息就当作不是
        }

        lock (VendorCache)
        {
            VendorCache[path] = hit;
        }
        return hit;
    }

    public static string? TryGetPath(uint pid)
    {
        var h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            var size = sb.Capacity;
            return Native.QueryFullProcessImageNameW(h, 0, sb, ref size) ? sb.ToString() : null;
        }
        finally
        {
            Native.CloseHandle(h);
        }
    }

    private static string? TryVersion(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        try
        {
            var vi = FileVersionInfo.GetVersionInfo(path);
            return string.IsNullOrWhiteSpace(vi.FileVersion) ? vi.ProductVersion : vi.FileVersion;
        }
        catch
        {
            return null;
        }
    }
}
