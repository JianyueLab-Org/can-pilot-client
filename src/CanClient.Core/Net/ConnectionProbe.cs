using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using CanClient.Core.Util;

namespace CanClient.Core.Net;

/// <summary>一项连接质量检测的结果。时间单位毫秒。</summary>
public sealed record ProbeResult(
    string Name,
    string Endpoint,
    int Sent,
    int Received,
    double? Min,
    double? Average,
    double? Max,
    double? Jitter,
    string? Error = null,
    string? Extra = null)
{
    public double Loss => Sent == 0 ? 1.0 : 1.0 - (double)Received / Sent;

    /// <summary>优 / 良 / 一般 / 差 / 不通。</summary>
    public string Grade => ConnectionProbe.Grade(this);

    public string Summary
    {
        get
        {
            if (Received == 0)
                return $"{Name}：不通（{Error ?? "没有回应"}）";
            static string Ms(double? v) => v is { } x ? x.ToString("F0", CultureInfo.InvariantCulture) : "--";
            var text = $"{Name}：{Grade}  平均 {Ms(Average)} ms（{Ms(Min)}–{Ms(Max)}），抖动 {Ms(Jitter)} ms，丢包 {Loss * 100:F0}%（{Received}/{Sent}）";
            return Extra is null ? text : $"{text}  {Extra}";
        }
    }
}

/// <summary>
/// 设置里的"连接质量"检测：不需要登录，直接量到服务器的网络状况。
///
///   FSD    反复建 TCP 连接，量握手时间（FSD 没有不登录就能用的 ping）。建好立刻关，服务端只当是一次没登录的断开。
///   语音   Mumble 的服务器信息 ping（UDP，12 字节请求 / 24 字节回复，不需要认证），量往返、抖动和丢包；
///          另外建一次 TCP 连接量握手。UDP 不通时语音只能走 TCP 隧道，延迟更高、卡顿更明显。
/// </summary>
public static class ConnectionProbe
{
    private static readonly Logger Log = Util.Log.For("probe");
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(3);

    internal static string Grade(ProbeResult r)
    {
        if (r.Received == 0 || r.Average is not { } avg)
            return "不通";
        var jitter = r.Jitter ?? 0;
        if (r.Loss >= 0.10 || avg >= 300 || jitter >= 80)
            return "差";
        if (r.Loss > 0 || avg >= 150 || jitter >= 40)
            return "一般";
        if (avg >= 80 || jitter >= 20)
            return "良";
        return "优";
    }

    /// <summary>平均、最小、最大、抖动（相邻两次的差的平均，RFC 3550 的思路）。</summary>
    internal static ProbeResult Summarize(string name, string endpoint, int sent, IReadOnlyList<double> samples,
        string? error = null, string? extra = null)
    {
        if (samples.Count == 0)
            return new ProbeResult(name, endpoint, sent, 0, null, null, null, null, error, extra);
        double? jitter = samples.Count < 2 ? 0 : samples.Zip(samples.Skip(1), (a, b) => Math.Abs(b - a)).Average();
        return new ProbeResult(name, endpoint, sent, samples.Count, samples.Min(), samples.Average(), samples.Max(),
            jitter, error, extra);
    }

    /// <summary>
    /// 选要测的地址：和真正连接一样走 <see cref="DualStack.Connect"/> 的回退顺序，用第一个连得上的；
    /// 不然双栈服务器的首选地址不通时，这里会把实际能连上的服务器报成"不通"。全都连不上就退回计划里的第一个，
    /// 让后面的测量照实报失败。
    /// </summary>
    private static IPAddress PickAddress(string host, int port, IpPreference preference, CancellationToken token)
    {
        host = host.Trim();
        var plan = DualStack.Plan(DualStack.Resolve(host, token), preference);
        if (plan.Addresses.Count == 0)
            throw new SocketException((int)SocketError.HostNotFound);
        try
        {
            using var socket = DualStack.Connect(host, port, preference, null, token);
            if (socket.RemoteEndPoint is IPEndPoint { Address: var address })
                return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        }
        catch (Exception e) when (e is SocketException or IOException or TimeoutException)
        {
            Log.Info($"{host}:{port} not reachable over any address: {e.Message}");
        }
        return plan.Addresses[0];
    }

    private static string Describe(IPAddress address, int port) =>
        $"{new IPEndPoint(address, port)}（{DualStack.Name(address.AddressFamily)}）";

    /// <summary>建 count 次 TCP 连接，量握手时间。</summary>
    public static async Task<ProbeResult> TcpAsync(string name, string host, int port, IpPreference preference,
        int count, CancellationToken token)
    {
        IPAddress address;
        try
        {
            address = await Task.Run(() => PickAddress(host, port, preference, token), token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return Summarize(name, $"{host}:{port}", count, [], $"解析 {host} 失败：{e.Message}");
        }
        var endpoint = new IPEndPoint(address, port);
        var samples = new List<double>();
        string? error = null;
        for (var i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            using var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            attempt.CancelAfter(AttemptTimeout);
            var clock = Stopwatch.StartNew();
            try
            {
                await socket.ConnectAsync(endpoint, attempt.Token).ConfigureAwait(false);
                samples.Add(clock.Elapsed.TotalMilliseconds);
                try { socket.Shutdown(SocketShutdown.Both); } catch (SocketException) { }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                error = $"{AttemptTimeout.TotalSeconds:F0} 秒内没连上";
            }
            catch (SocketException e)
            {
                error = e.Message;
            }
            if (i < count - 1)
                await Task.Delay(300, token).ConfigureAwait(false);
        }
        Log.Info($"{name} {endpoint}: {samples.Count}/{count} TCP connects");
        return Summarize(name, Describe(address, port), count, samples, error);
    }

    /// <summary>Mumble 的服务器信息 ping 请求：4 字节 0 + 8 字节标识（回复里原样带回）。</summary>
    internal static byte[] MumblePingRequest(ulong ident)
    {
        var packet = new byte[12];
        BinaryPrimitives.WriteUInt64BigEndian(packet.AsSpan(4), ident);
        return packet;
    }

    /// <summary>解析 24 字节回复：版本、标识、在线人数、人数上限、每人带宽。不是回复就返回 null。</summary>
    internal static (ulong Ident, string Version, uint Users, uint MaxUsers)? ParseMumblePingReply(ReadOnlySpan<byte> reply)
    {
        if (reply.Length < 24)
            return null;
        var version = BinaryPrimitives.ReadUInt32BigEndian(reply);
        var ident = BinaryPrimitives.ReadUInt64BigEndian(reply[4..]);
        var users = BinaryPrimitives.ReadUInt32BigEndian(reply[12..]);
        var max = BinaryPrimitives.ReadUInt32BigEndian(reply[16..]);
        return (ident, $"{(version >> 16) & 0xFF}.{(version >> 8) & 0xFF}.{version & 0xFF}", users, max);
    }

    /// <summary>发 count 个 Mumble UDP ping（间隔 200 ms），量往返、抖动和丢包。</summary>
    public static async Task<ProbeResult> MumbleUdpAsync(string host, int port, IpPreference preference, int count,
        CancellationToken token)
    {
        const string name = "语音 UDP";
        IPAddress address;
        try
        {
            address = await Task.Run(() => PickAddress(host, port, preference, token), token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return Summarize(name, $"{host}:{port}", count, [], $"解析 {host} 失败：{e.Message}");
        }
        var endpoint = new IPEndPoint(address, port);
        using var udp = new UdpClient(address.AddressFamily);
        // 先绑本地端口：收包线程比第一次发送先跑，Windows 上没绑定就 ReceiveAsync 会直接抛 InvalidOperationException
        udp.Client.Bind(new IPEndPoint(
            address.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
        var sent = new Dictionary<ulong, long>();
        var samples = new List<double>();
        string? extra = null;
        string? error = null;

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var receiver = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                UdpReceiveResult result;
                try
                {
                    result = await udp.ReceiveAsync(stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { return; }
                catch (SocketException e)
                {
                    // Windows 上对端端口不可达会以 ConnectionReset 冒出来，接着收就行
                    error = e.Message;
                    continue;
                }
                var now = Stopwatch.GetTimestamp();
                if (ParseMumblePingReply(result.Buffer) is not { } reply)
                    continue;
                lock (sent)
                {
                    if (!sent.Remove(reply.Ident, out var stamp))
                        continue;
                    samples.Add(Stopwatch.GetElapsedTime(stamp, now).TotalMilliseconds);
                }
                extra = $"服务器 Mumble {reply.Version}，在线 {reply.Users}/{reply.MaxUsers}";
            }
        }, CancellationToken.None);

        try
        {
            for (var i = 0; i < count; i++)
            {
                var ident = (ulong)Stopwatch.GetTimestamp() ^ (ulong)i;
                lock (sent)
                    sent[ident] = Stopwatch.GetTimestamp();
                try
                {
                    await udp.SendAsync(MumblePingRequest(ident), endpoint, token).ConfigureAwait(false);
                }
                catch (SocketException e)
                {
                    error = e.Message;
                }
                await Task.Delay(200, token).ConfigureAwait(false);
            }
            // 给最后几个包留点回程时间
            await Task.Delay(AttemptTimeout / 2, token).ConfigureAwait(false);
        }
        finally
        {
            stop.Cancel();
            await receiver.ConfigureAwait(false);
        }

        List<double> copy;
        lock (sent)
            copy = samples.ToList();
        Log.Info($"voice UDP ping {endpoint}: {copy.Count}/{count} replies");
        return Summarize(name, Describe(address, port), count, copy,
            copy.Count == 0 ? error ?? "UDP 被拦截或服务器不回 ping，语音只能走 TCP（延迟更高）" : null, extra);
    }
}
