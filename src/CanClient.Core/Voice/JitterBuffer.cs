namespace CanClient.Core.Voice;

/// <summary>一个还没解码的 Opus 包。帧号按 10 ms 计（Mumble 的规矩），Samples 是 48 kHz 下的采样数。</summary>
internal readonly record struct BufferedPacket(byte[] Audio, ulong Sequence, int Samples, uint Context, bool Terminator, double Arrival)
{
    public int Span => Samples / 480;
}

/// <summary>
/// 一个发话者的编码包重排与有界播放时钟。缺的包由调用方用同一个 Opus 解码器做 PLC。
///
/// 逐行对应 pymumble_udp 的 jitterbuffer.py（JianyueLab-Org/can-audio#101）：每轮发话先垫约 40 ms，
/// 按上一轮观察到的到包抖动在下一轮调整，最高 100 ms；句中不变速。连续缺包最多补 80 ms 后结束，
/// 迟到包和重复包丢弃，停话标记终止补偿。时间由调用方传入（秒，单调时钟），便于测试。
/// 不是线程安全的，调用方加锁。
/// </summary>
internal sealed class JitterBuffer
{
    public const double MinDelay = 0.040;
    public const double MaxDelay = 0.100;
    public const int MaxSpan = 24;
    public const int MaxMissing = 8;
    public const double RestartAfter = 0.200;

    private readonly Dictionary<ulong, BufferedPacket> _packets = new();
    private ulong? _sequence;
    private double _deadline;
    private double? _lastArrival;
    private double? _lastTransit;
    private double _jitter;
    private int _missing;
    private uint _context;
    private bool _started;
    private ulong? _playedUntil;
    // 上一个弹出的是停话标记，但后面已经排着下一轮的包：下一次 Pop 时再要求重置解码器
    private bool _boundary;
    // 等在两轮之间时，上一轮结束的位置：下一轮的起点最多往前挪到这里
    private ulong _boundaryFloor;

    public double Delay { get; private set; } = MinDelay;
    public bool ResetDecoder { get; set; }
    public int Queued => _packets.Count;
    public bool Active => _sequence is not null;
    public int Late { get; private set; }
    public int Duplicate { get; private set; }
    public int Concealed { get; private set; }

    public void Clear()
    {
        _packets.Clear();
        _sequence = null;
        _started = false;
        _lastTransit = null;
        _boundary = false;
    }

    public void Put(BufferedPacket packet)
    {
        if (_sequence is null)
        {
            if (_playedUntil is { } played && _lastArrival is { } last &&
                packet.Arrival - last < RestartAfter && packet.Sequence < played)
            {
                Late++;
                return;
            }
            Start(packet);
        }
        else if (packet.Context != _context || packet.Arrival - _lastArrival >= RestartAfter)
        {
            Start(packet);
        }
        var sequence = _sequence!.Value;
        if (!_started && packet.Sequence < sequence && sequence - packet.Sequence <= MaxSpan)
            _sequence = sequence = packet.Sequence;
        else if (_boundary && packet.Sequence < sequence && packet.Sequence >= _boundaryFloor)
        {
            // 两轮之间还没开始播下一轮：比已排着的第一个包更早的包是下一轮的开头（乱序晚到），
            // 起点往前挪，播放期限按帧号同步提前，不越过上一轮的结尾
            _deadline -= (sequence - packet.Sequence) * 0.01;
            _sequence = sequence = packet.Sequence;
        }
        if (packet.Sequence < sequence || packet.Sequence - sequence + (ulong)packet.Span > MaxSpan)
        {
            Late++;
            return;
        }
        if (_packets.ContainsKey(packet.Sequence) || _packets.Values.Any(queued =>
                packet.Sequence < queued.Sequence + (ulong)queued.Span &&
                queued.Sequence < packet.Sequence + (ulong)packet.Span))
        {
            Duplicate++;
            return;
        }
        var transit = packet.Arrival - packet.Sequence * 0.01;
        if (_lastTransit is { } previous)
            _jitter += (Math.Abs(transit - previous) - _jitter) / 16;
        _lastTransit = transit;
        _lastArrival = packet.Arrival;
        _packets[packet.Sequence] = packet;
    }

    private void Start(BufferedPacket packet)
    {
        Clear();
        Delay = Math.Min(MaxDelay, MinDelay + 4 * _jitter);
        _sequence = packet.Sequence;
        _deadline = packet.Arrival + Delay;
        _lastArrival = packet.Arrival;
        _context = packet.Context;
        _missing = 0;
        ResetDecoder = true;
        _playedUntil = null;
    }

    /// <summary>
    /// 取下一个到期的包。没到期返回 null；缺包时返回 Samples=480、Audio 为空的占位包，concealed=true。
    /// ending=true 表示这一轮发话到此为止（停话标记或连续缺包到上限）。
    /// </summary>
    public (BufferedPacket Packet, bool Ending, bool Concealed)? Pop(double now)
    {
        if (_sequence is not { } sequence || now + 1e-9 < _deadline)
            return null;
        if (now - _deadline > MaxSpan * 0.01)
        {
            // 调度停顿太久，追不上了：整轮丢掉，下个包重新开始
            Clear();
            return null;
        }
        _started = true;
        if (_boundary)
        {
            _boundary = false;
            ResetDecoder = true;
        }
        if (_packets.Remove(sequence, out var packet))
        {
            _missing = 0;
            _sequence = sequence + (ulong)packet.Span;
            _playedUntil = _sequence;
            _deadline += packet.Span * 0.01;
            if (!packet.Terminator)
                return (packet, false, false);
            if (_packets.Count == 0)
            {
                Clear();
                return (packet, true, false);
            }
            // 停话标记一律是这一轮的结束。下一轮的包已经排着（松开 PTT 马上又按下）：
            // 留着它们，直接跳到下一轮的第一个包，中间的空档按原来的时间静音等待、不做 PLC；
            // 下一轮从重置过的解码器开始、淡入
            var next = _packets.Keys.Min();
            _boundaryFloor = _sequence.Value;
            _deadline += (next - _sequence.Value) * 0.01;
            _sequence = next;
            _boundary = true;
            return (packet, true, false);
        }
        _missing++;
        Concealed++;
        var filler = new BufferedPacket(Array.Empty<byte>(), sequence, 480, _context, false, now);
        _sequence = sequence + 1;
        _playedUntil = _sequence;
        _deadline += 0.01;
        var stop = _missing >= MaxMissing;
        if (stop)
            Clear();
        return (filler, stop, true);
    }
}
