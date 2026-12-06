namespace CanClient.Core.Voice;

/// <summary>到期解码出来的一段 PCM。Concealed 表示这段是 PLC 合成的，不是对方真说的。</summary>
internal readonly record struct PlayoutChunk(short[] Pcm, uint Context, bool Concealed, bool Ending);

/// <summary>
/// 一个发话者的接收流：编码包进 <see cref="JitterBuffer"/>，到播放期限才用这个人自己的 Opus 解码器解；
/// 缺包用同一个解码器的 PLC 合成，首尾各做 10 ms 的正弦淡入淡出。对应 pymumble_udp soundqueue.py 的
/// _buffer_packet / playout。网络线程调 <see cref="Put"/>，播放线程调 <see cref="Playout"/>。
/// </summary>
internal sealed class ReceiveStream : IDisposable
{
    private const int FadeSamples = 480;

    private readonly object _lock = new();
    private readonly JitterBuffer _jitter = new();
    private readonly Func<OpusDecoder> _createDecoder;
    private OpusDecoder? _decoder;
    private bool _fadeIn = true;

    public ReceiveStream(Func<OpusDecoder>? createDecoder = null) =>
        _createDecoder = createDecoder ?? (() => new OpusDecoder());

    internal JitterBuffer Jitter => _jitter;

    /// <summary>收到一个包。不合法的包（长度不是 10 ms 整数倍、超过 120 ms）直接丢掉，返回 false。</summary>
    public bool Put(byte[] opus, ulong sequence, uint context, bool terminator, double now)
    {
        var samples = opus.Length == 0 ? 0 : OpusPacket.Samples(opus);
        if (samples < 0 || samples % 480 != 0)
            return false;
        if (samples == 0 && !terminator)
            return false;
        lock (_lock)
            _jitter.Put(new BufferedPacket(opus, sequence, samples, context, terminator, now));
        return true;
    }

    /// <summary>把到期的包都解出来。</summary>
    public List<PlayoutChunk> Playout(double now)
    {
        var chunks = new List<PlayoutChunk>();
        lock (_lock)
        {
            while (_jitter.Pop(now) is { } popped)
            {
                var (packet, ending, concealed) = popped;
                _decoder ??= _createDecoder();
                if (_jitter.ResetDecoder)
                {
                    _decoder.Reset();
                    _jitter.ResetDecoder = false;
                    _fadeIn = true;
                }
                if (packet.Samples == 0)
                {
                    // 空的停话标记（pymumble_udp 松开 PTT 后单独补的）：上一段音频已经交出去了，
                    // 交一个空的结束块，由混音器给这个人还没播的尾巴做淡出
                    if (ending)
                        chunks.Add(new PlayoutChunk(Array.Empty<short>(), packet.Context, false, true));
                    continue;
                }
                var pcm = new short[packet.Samples];
                var decoded = _decoder.Decode(packet.Audio, pcm);
                if (decoded != packet.Samples)
                {
                    // 坏包：当丢包处理
                    decoded = _decoder.Decode(ReadOnlySpan<byte>.Empty, pcm);
                    concealed = true;
                    if (decoded <= 0)
                        continue;
                }
                if (_fadeIn || ending)
                    Fade(pcm, _fadeIn, ending);
                _fadeIn = false;
                chunks.Add(new PlayoutChunk(pcm, packet.Context, concealed, ending));
            }
        }
        return chunks;
    }

    internal static void Fade(Span<short> pcm, bool fadeIn, bool fadeOut)
    {
        var count = Math.Min(FadeSamples, pcm.Length);
        for (var i = 0; i < count; i++)
        {
            var gain = Math.Sin(i * Math.PI / (2 * count));
            if (fadeIn)
                pcm[i] = (short)(pcm[i] * gain);
            if (fadeOut)
            {
                var j = pcm.Length - i - 1;
                pcm[j] = (short)(pcm[j] * gain);
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _decoder?.Dispose();
            _decoder = null;
            _jitter.Clear();
        }
    }
}
