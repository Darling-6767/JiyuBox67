using System.Net;
using System.Net.Sockets;
using System.Text;

namespace JiyuBox.Core;

/// <summary>
/// 同学机 UDP 操作。极域学生端的 DMOC 协议 UDP 包不做来源校验（公开协议分析：
/// ht0Ruial/Jiyu_udp_attack 及后续移植），默认目标端口 4705。
/// 支持：发消息、执行命令、远程关机、远程重启。目标可写单个 IP、末段范围（x.x.x.10-30）、
/// 完整区间（x.x.x.10-x.x.x.30）或 CIDR（x.x.x.0/24）。
/// </summary>
public static class ClassmateService
{
    public const int DefaultPort = 4705;

    public static ActionOutcome SendMessage(string targetSpec, int port, string message) =>
        Send(targetSpec, port, BuildMessage(message), "消息");

    public static ActionOutcome ExecuteCommand(string targetSpec, int port, string command) =>
        Send(targetSpec, port, BuildCommand(command), "命令");

    public static ActionOutcome Shutdown(string targetSpec, int port) =>
        Send(targetSpec, port, ClassmatePayloads.Shutdown, "关机");

    public static ActionOutcome Reboot(string targetSpec, int port) =>
        Send(targetSpec, port, ClassmatePayloads.Reboot, "重启");

    public static byte[] BuildMessage(string? message)
    {
        var packet = (byte[])ClassmatePayloads.Message.Clone();
        WriteUtf16(packet, 56, message);
        return packet;
    }

    public static byte[] BuildCommand(string? command)
    {
        var packet = (byte[])ClassmatePayloads.Command.Clone();
        WriteUtf16(packet, 578, command);
        return packet;
    }

    private static void WriteUtf16(byte[] packet, int offset, string? text)
    {
        var bytes = Encoding.Unicode.GetBytes(text ?? "");
        var max = packet.Length - offset;
        if (bytes.Length > max) bytes = bytes[..max]; // 越界时截断，避免破坏包结构
        Buffer.BlockCopy(bytes, 0, packet, offset, bytes.Length);
    }

    /// <summary>
    /// 解析目标地址：支持 "a.b.c.d"、"a.b.c.d-e"（末段范围）、"a.b.c.d-a.b.c.e"（完整区间）、
    /// "a.b.c.0/24"（CIDR）；多个目标可用 ; 或 , 分隔。
    /// </summary>
    public static List<string> ExpandTargets(string? spec)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(spec)) return result;

        foreach (var raw in spec.Split(new[] { ';', ',', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var token = raw.Trim();
            if (token.Length == 0) continue;

            if (token.Contains('-'))
            {
                var parts = token.Split('-', 2);
                var startIp = ParseIpv4(parts[0]);
                var sb = startIp.GetAddressBytes();
                int startLast = sb[3];
                int endLast;
                if (parts[1].Contains('.'))
                {
                    var endIp = ParseIpv4(parts[1]);
                    var eb = endIp.GetAddressBytes();
                    if (eb[0] != sb[0] || eb[1] != sb[1] || eb[2] != sb[2])
                        throw new FormatException("IP 区间只能在同一 C 段内");
                    endLast = eb[3];
                }
                else if (int.TryParse(parts[1], out var n) && n >= 0 && n <= 255)
                {
                    endLast = n;
                }
                else
                {
                    throw new FormatException("IP 区间格式错误：" + token);
                }

                if (endLast < startLast) throw new FormatException("IP 区间结束地址小于起始地址");
                for (var i = startLast; i <= endLast; i++)
                    result.Add($"{sb[0]}.{sb[1]}.{sb[2]}.{i}");
                continue;
            }

            if (token.Contains('/'))
            {
                var parts = token.Split('/', 2);
                if (!int.TryParse(parts[1], out var prefix) || prefix < 24 || prefix > 32)
                    throw new FormatException("CIDR 仅支持 /24 到 /32");
                var baseIp = ParseIpv4(parts[0]);
                var bb = baseIp.GetAddressBytes();
                var mask = prefix == 32 ? 0xFFFFFFFFu : (0xFFFFFFFFu << (32 - prefix));
                var start = ((uint)bb[0] << 24 | (uint)bb[1] << 16 | (uint)bb[2] << 8 | bb[3]) & mask;
                var count = 1u << (32 - prefix);
                // 与常见工具一致：/30 及更小网段跳过网络地址和广播地址（/24 即 1..254）
                var first = prefix <= 30 ? 1u : 0u;
                var last = prefix <= 30 ? count - 1 : count;
                for (var i = first; i < last; i++)
                {
                    var v = start + i;
                    result.Add($"{(v >> 24) & 255}.{(v >> 16) & 255}.{(v >> 8) & 255}.{v & 255}");
                }
                continue;
            }

            // 单个 IP
            var single = ParseIpv4(token);
            result.Add(single.ToString());
        }

        return result.Distinct().ToList();
    }

    private static IPAddress ParseIpv4(string s)
    {
        if (!IPAddress.TryParse(s.Trim(), out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
            throw new FormatException("IP 地址格式错误：" + s);
        return ip;
    }

    private static ActionOutcome Send(string targetSpec, int port, byte[] payload, string label)
    {
        List<string> targets;
        try
        {
            targets = ExpandTargets(targetSpec);
        }
        catch (Exception ex)
        {
            return ActionOutcome.Fail("目标地址有误：" + ex.Message, targetSpec ?? "");
        }

        if (targets.Count == 0) return ActionOutcome.Fail("没有可发送的目标", targetSpec ?? "");
        if (port <= 0 || port > 65535) return ActionOutcome.Fail("端口无效", port.ToString());

        var okIps = new List<string>();
        var fail = new List<string>();
        using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        sock.EnableBroadcast = true;

        foreach (var ip in targets)
        {
            try
            {
                sock.SendTo(payload, new IPEndPoint(IPAddress.Parse(ip), port));
                okIps.Add(ip);
            }
            catch (Exception ex)
            {
                fail.Add($"{ip}: {ex.Message}");
            }
        }

        if (okIps.Count == 0)
            return ActionOutcome.Fail($"发送失败（{label}）：0/{targets.Count}", string.Join("; ", fail));

        var shown = okIps.Count > 8 ? string.Join(", ", okIps.Take(8)) + " ..." : string.Join(", ", okIps);
        return fail.Count == 0
            ? ActionOutcome.Ok($"已发送{label}给 {okIps.Count} 个目标（端口 {port}）", shown)
            : ActionOutcome.Ok($"发送{label}成功 {okIps.Count}，失败 {fail.Count}", $"失败: {string.Join("; ", fail)}");
    }
}
