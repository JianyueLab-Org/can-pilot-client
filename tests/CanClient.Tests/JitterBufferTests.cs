using CanClient.Core.Voice;

namespace CanClient.Tests;

/// <summary>接收抖动缓冲 + Opus PLC，对应 pymumble_udp 的 test_soundqueue.py。</summary>
public class JitterBufferTests
{
    private static BufferedPacket P(ulong sequence, double arrival, int samples = 960, bool terminator = false,
        uint context = 0) =>
        new(new byte[] { 1 }, sequence, samples, context, terminator, arrival);

    private static List<(ulong Sequence, bool Ending, bool Concealed)> Drain(JitterBuffer buffer, double now)
    {
        var result = new List<(ulong, bool, bool)>();
        while (buffer.Pop(now) is { } popped)
            result.Add((popped.Packet.Sequence, popped.Ending, popped.Concealed));
        return result;
    }

    [Fact]
    public void WaitsAndReordersBeforeDecoding()
    {
        var buffer = new JitterBuffer();
        buffer.Put(P(0, 0.000));
        buffer.Put(P(4, 0.005));
        buffer.Put(P(2, 0.010));
        Assert.Null(buffer.Pop(0.039));
        Assert.Equal(new ulong[] { 0, 2, 4 }, Drain(buffer, 0.080).Select(p => p.Sequence));
    }

    [Fact]
    public void EarlierPacketBeforePlaybackStartsMovesTheStart()
    {
        var buffer = new JitterBuffer();
        buffer.Put(P(2, 0.000));
        buffer.Put(P(0, 0.003));
        Assert.Equal(new ulong[] { 0, 2 }, Drain(buffer, 0.060).Select(p => p.Sequence));
    }

    [Fact]
    public void MissingPacketIsConcealedOnlyAtItsDeadline()
    {
        var buffer = new JitterBuffer();
        buffer.Put(P(0, 0.0));
        buffer.Put(P(4, 0.04));
        Assert.Equal(new[] { (0ul, false, false) }, Drain(buffer, 0.045));
        var tail = Drain(buffer, 0.080);
        Assert.Equal(new[] { (2ul, false, true), (3ul, false, true), (4ul, false, false) }, tail);
        Assert.Equal(2, buffer.Concealed);
    }

    [Fact]
    public void LateAndDuplicatePacketsAreDropped()
    {
        var buffer = new JitterBuffer();
        buffer.Put(P(0, 0.0));
        buffer.Put(P(0, 0.001));      // 同一个包
        buffer.Put(P(1, 0.002));      // 和 0 重叠（0 是 20 ms）
        Assert.Equal(2, buffer.Duplicate);
        Drain(buffer, 0.05);
        buffer.Put(P(0, 0.051));      // 已经播过了
        Assert.Equal(1, buffer.Late);
    }

    [Fact]
    public void LossHasABoundedTail()
    {
        var buffer = new JitterBuffer();
        buffer.Put(P(0, 0.0));
        var popped = new List<(ulong Sequence, bool Ending, bool Concealed)>();
        for (var t = 0.0; t < 0.5; t += 0.005)
            popped.AddRange(Drain(buffer, t));
        Assert.Equal(1 + JitterBuffer.MaxMissing, popped.Count);
        Assert.True(popped[^1].Ending);
        Assert.All(popped.Skip(1), p => Assert.True(p.Concealed));
        Assert.False(buffer.Active);
    }

    [Fact]
    public void TerminatorEndsWithoutConcealmentAndLateTailDoesNotRestart()
    {
        var buffer = new JitterBuffer();
        buffer.Put(P(0, 0.0));
        buffer.Put(P(2, 0.02, samples: 0, terminator: true));
        var popped = Drain(buffer, 0.1);
        Assert.Equal(new[] { (0ul, false, false), (2ul, true, false) }, popped);
        Assert.False(buffer.Active);
        buffer.Put(P(1, 0.11));       // 停话后才到的旧包
        Assert.False(buffer.Active);
        Assert.Equal(1, buffer.Late);
    }

    [Fact]
    public void JitterRaisesTheNextBurstDelayWithinTheLimit()
    {
        var buffer = new JitterBuffer();
        var arrival = 0.0;
        for (ulong s = 0; s < 200; s += 2)
        {
            arrival += s % 4 == 0 ? 0.0 : 0.04;
            buffer.Put(P(s, arrival));
            Drain(buffer, arrival);
        }
        buffer.Put(P(1000, arrival + 1.0));   // 停顿超过 RestartAfter：新的一轮
        Assert.True(buffer.Delay > JitterBuffer.MinDelay);
        Assert.True(buffer.Delay <= JitterBuffer.MaxDelay);
    }

    [Fact]
    public void LongSchedulerStallDropsTheBurst()
    {
        var buffer = new JitterBuffer();
        buffer.Put(P(0, 0.0));
        Assert.Empty(Drain(buffer, 1.0));
        Assert.False(buffer.Active);
    }

    [Fact]
    public void ContextChangeStartsANewBurst()
    {
        var buffer = new JitterBuffer();
        buffer.Put(P(0, 0.0, context: 0));
        buffer.Put(P(2, 0.01, context: 3));
        Assert.True(buffer.ResetDecoder);
        Assert.Equal(new ulong[] { 2 }, Drain(buffer, 0.06).Select(p => p.Sequence));
    }

    [Theory]
    [InlineData(new byte[] { 0x00 }, 480)]          // SILK 10 ms，一帧
    [InlineData(new byte[] { 0x08 }, 960)]          // SILK 20 ms
    [InlineData(new byte[] { 0x78 }, 960)]          // Hybrid 20 ms
    [InlineData(new byte[] { 0xF8 }, 960)]          // CELT 20 ms
    [InlineData(new byte[] { 0xF9 }, 1920)]         // 两帧
    [InlineData(new byte[] { 0xFB, 0x03 }, 2880)]   // code 3，三帧
    [InlineData(new byte[] { 0xFB, 0x07 }, -1)]     // 140 ms，超出上限
    [InlineData(new byte[] { 0xFB }, -1)]           // code 3 缺帧数字节
    [InlineData(new byte[0], -1)]
    public void OpusPacketSampleCount(byte[] packet, int expected) =>
        Assert.Equal(expected, OpusPacket.Samples(packet));

    private static byte[] Tone(OpusEncoder encoder, int frame)
    {
        var pcm = new short[960];
        for (var i = 0; i < pcm.Length; i++)
            pcm[i] = (short)(8000 * Math.Sin(2 * Math.PI * 440 * (frame * 960 + i) / 48000.0));
        return encoder.Encode(pcm);
    }

    [Fact]
    public void RealOpusPlcFillsALostPacketWithAudio()
    {
        using var encoder = new OpusEncoder();
        using var stream = new ReceiveStream();
        // 0、2、6 到了，4 丢了
        foreach (var frame in new[] { 0, 1, 3 })
            Assert.True(stream.Put(Tone(encoder, frame), (ulong)frame * 2, 0, false, 0.001 * frame));
        var chunks = new List<PlayoutChunk>();
        for (var t = 0.0; t < 0.2; t += 0.005)
            chunks.AddRange(stream.Playout(t));
        Assert.Equal(new[] { false, false, true, true, false }, chunks.Take(5).Select(c => c.Concealed));
        var concealed = chunks.Where(c => c.Concealed).Take(2).SelectMany(c => c.Pcm).ToArray();
        Assert.Equal(960, concealed.Length);
        Assert.Contains(concealed, s => Math.Abs((int)s) > 100);
        // 第一段淡入：开头是静的
        Assert.Equal(0, chunks[0].Pcm[0]);
    }

    [Fact]
    public void EmptyTerminatorIsAcceptedButSilentPacketsAreNot()
    {
        using var stream = new ReceiveStream();
        Assert.False(stream.Put(Array.Empty<byte>(), 0, 0, false, 0));
        Assert.False(stream.Put(new byte[] { 0x80 }, 0, 0, false, 0));   // CELT 2.5 ms，不是 10 ms 的整数倍
        Assert.True(stream.Put(Array.Empty<byte>(), 0, 0, true, 0));
    }

    [Fact]
    public void TerminatorIsABoundaryEvenWhenTheNextBurstIsAlreadyQueued()
    {
        var buffer = new JitterBuffer();
        buffer.Put(P(0, 0.000, terminator: true));   // 带音频的停话包
        buffer.Put(P(6, 0.010));                     // 马上又按下 PTT：下一轮已经到了
        var first = buffer.Pop(0.040);
        Assert.NotNull(first);
        Assert.True(first.Value.Ending);
        buffer.ResetDecoder = false;                 // 上一轮开始时的重置已经被消费
        // 2..5 是两轮之间的空档：按时静音等待，不做 PLC
        Assert.Null(buffer.Pop(0.095));
        Assert.Equal(0, buffer.Concealed);
        var next = buffer.Pop(0.100);
        Assert.NotNull(next);
        Assert.Equal(6ul, next.Value.Packet.Sequence);
        Assert.False(next.Value.Concealed);
        Assert.True(buffer.ResetDecoder);            // 下一轮从干净的解码器开始
    }

    [Fact]
    public void ReorderedStartOfTheNextBurstIsStillAcceptedAtTheBoundary()
    {
        var buffer = new JitterBuffer();
        buffer.Put(P(0, 0.000, terminator: true));
        buffer.Put(P(6, 0.010));
        Assert.True(buffer.Pop(0.040)!.Value.Ending);
        buffer.Put(P(4, 0.045));                     // 下一轮更早的包乱序晚到，离它的期限 80 ms 还早
        Assert.Equal(0, buffer.Late);
        Assert.Null(buffer.Pop(0.075));
        Assert.Equal(new ulong[] { 4, 6 }, Drain(buffer, 0.100).Select(p => p.Sequence));
        Assert.Equal(0, buffer.Concealed);
        buffer.Put(P(0, 0.101));                     // 上一轮已经播过的位置仍然算迟到
        Assert.Equal(1, buffer.Late);
    }

    [Fact]
    public void BoundaryDoesNotMoveBeforeTheFinishedBurst()
    {
        var buffer = new JitterBuffer();
        buffer.Put(P(0, 0.000, terminator: true));
        buffer.Put(P(6, 0.010));
        buffer.Pop(0.040);
        buffer.Put(P(1, 0.045));                     // 落在上一轮里面（0 是 20 ms）
        Assert.Equal(1, buffer.Late);
    }

    [Fact]
    public void EmptyTerminatorAfterAudioYieldsAnEndingChunk()
    {
        using var encoder = new OpusEncoder();
        using var stream = new ReceiveStream();
        Assert.True(stream.Put(Tone(encoder, 0), 0, 0, false, 0.0));
        Assert.True(stream.Put(Array.Empty<byte>(), 2, 0, true, 0.01));
        var chunks = stream.Playout(0.1);
        Assert.Equal(2, chunks.Count);
        Assert.False(chunks[0].Ending);
        Assert.True(chunks[1].Ending);
        Assert.Empty(chunks[1].Pcm);
    }

    [Fact]
    public void MixerFadesTheUnplayedTailAcrossChunks()
    {
        var mixer = new RxMixer();
        mixer.Enqueue(1, Enumerable.Repeat((short)1000, 960).ToArray());
        mixer.Enqueue(1, Enumerable.Repeat((short)1000, 240).ToArray());   // 淡出跨两个块
        mixer.FadeOut(1);
        var bytes = new byte[(RxMixer.LeadInSamples + 1200) * 2];
        mixer.Read(bytes, 0, bytes.Length);
        var pcm = new short[bytes.Length / 2];
        Buffer.BlockCopy(bytes, 0, pcm, 0, bytes.Length);
        var audio = pcm[RxMixer.LeadInSamples..];
        Assert.Equal(1000, audio[0]);
        Assert.Equal(1000, audio[1200 - 481]);       // 淡出之前不动
        Assert.True(audio[1200 - 480] < 1000);
        Assert.Equal(0, audio[^1]);
        for (var i = 1200 - 480; i < 1199; i++)
            Assert.True(audio[i] >= audio[i + 1]);   // 单调下降，没有跳变
    }

    [Fact]
    public void FadeShapesBothEnds()
    {
        var pcm = Enumerable.Repeat((short)1000, 1920).ToArray();
        ReceiveStream.Fade(pcm, fadeIn: true, fadeOut: true);
        Assert.Equal(0, pcm[0]);
        Assert.Equal(0, pcm[^1]);
        Assert.Equal(1000, pcm[960]);
    }
}
