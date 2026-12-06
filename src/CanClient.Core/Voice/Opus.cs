using System.Runtime.InteropServices;
using Concentus;
using Concentus.Enums;

namespace CanClient.Core.Voice;

/// <summary>
/// opus.dll（随 Windows 版发布）的最小封装。48 kHz 单声道，20 ms 一帧。
/// macOS / Linux 没有随包的 opus 原生库，<see cref="OpusEncoder"/> / <see cref="OpusDecoder"/> 改用 Concentus 的托管实现，
/// 码流和 libopus 互通。
/// </summary>
internal static class OpusNative
{
    private const string Dll = "opus.dll";

    public const int ApplicationVoip = 2048;
    public const int ApplicationAudio = 2049;
    public const int SetBitrateRequest = 4002;

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr opus_encoder_create(int fs, int channels, int application, out int error);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void opus_encoder_destroy(IntPtr encoder);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern unsafe int opus_encode(IntPtr encoder, short* pcm, int frameSize, byte* data, int maxDataBytes);

    // opus_encoder_ctl 是变参函数；Windows x64 上整数变参和普通参数走同一套寄存器，这样声明是对的
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int opus_encoder_ctl(IntPtr encoder, int request, int value);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr opus_decoder_create(int fs, int channels, out int error);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void opus_decoder_destroy(IntPtr decoder);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern unsafe int opus_decode(IntPtr decoder, byte* data, int length, short* pcm, int frameSize, int decodeFec);

    public const int ResetStateRequest = 4028;

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int opus_decoder_ctl(IntPtr decoder, int request);
}

/// <summary>按 RFC 6716 第 3 节的 TOC 字节算一个 Opus 包有多少采样（48 kHz），不用解码。</summary>
public static class OpusPacket
{
    /// <summary>采样数；包不合法返回 -1。</summary>
    public static int Samples(ReadOnlySpan<byte> packet)
    {
        if (packet.IsEmpty)
            return -1;
        var toc = packet[0];
        var config = toc >> 3;
        // 每帧采样数（48 kHz）：SILK 10/20/40/60 ms，Hybrid 10/20 ms，CELT 2.5/5/10/20 ms
        var frame = config < 12 ? new[] { 480, 960, 1920, 2880 }[config & 3]
            : config < 16 ? new[] { 480, 960 }[config & 1]
            : new[] { 120, 240, 480, 960 }[config & 3];
        int frames;
        switch (toc & 3)
        {
            case 0: frames = 1; break;
            case 3:
                if (packet.Length < 2)
                    return -1;
                frames = packet[1] & 0x3F;
                if (frames == 0)
                    return -1;
                break;
            default: frames = 2; break;
        }
        var samples = frames * frame;
        return samples > OpusDecoder.MaxFrameSamples ? -1 : samples;
    }
}

public sealed class OpusEncoder : IDisposable
{
    private IntPtr _handle;
    private readonly IOpusEncoder? _managed;

    public OpusEncoder(int sampleRate = 48000, int channels = 1, int application = OpusNative.ApplicationAudio)
    {
        if (!OperatingSystem.IsWindows())
        {
            _managed = OpusCodecFactory.CreateEncoder(sampleRate, channels, (OpusApplication)application, TextWriter.Null);
            return;
        }
        _handle = OpusNative.opus_encoder_create(sampleRate, channels, application, out var error);
        if (_handle == IntPtr.Zero || error != 0)
            throw new InvalidOperationException($"opus_encoder_create failed ({error})");
    }

    public int Bitrate
    {
        set
        {
            if (_managed is not null)
                _managed.Bitrate = value;
            else
                OpusNative.opus_encoder_ctl(_handle, OpusNative.SetBitrateRequest, value);
        }
    }

    public unsafe byte[] Encode(ReadOnlySpan<short> pcm)
    {
        Span<byte> buffer = stackalloc byte[1275];
        int length;
        if (_managed is not null)
        {
            length = _managed.Encode(pcm, pcm.Length, buffer, buffer.Length);
        }
        else
        {
            fixed (short* input = pcm)
            fixed (byte* output = buffer)
                length = OpusNative.opus_encode(_handle, input, pcm.Length, output, buffer.Length);
        }
        if (length < 0)
            throw new InvalidOperationException($"opus_encode failed ({length})");
        return buffer[..length].ToArray();
    }

    public void Dispose()
    {
        (_managed as IDisposable)?.Dispose();
        if (_handle != IntPtr.Zero)
        {
            OpusNative.opus_encoder_destroy(_handle);
            _handle = IntPtr.Zero;
        }
    }
}

public sealed class OpusDecoder : IDisposable
{
    // 一个 Opus 包最多 120 ms
    public const int MaxFrameSamples = 48000 * 120 / 1000;

    private IntPtr _handle;
    private readonly IOpusDecoder? _managed;

    public OpusDecoder(int sampleRate = 48000, int channels = 1)
    {
        if (!OperatingSystem.IsWindows())
        {
            _managed = OpusCodecFactory.CreateDecoder(sampleRate, channels, TextWriter.Null);
            return;
        }
        _handle = OpusNative.opus_decoder_create(sampleRate, channels, out var error);
        if (_handle == IntPtr.Zero || error != 0)
            throw new InvalidOperationException($"opus_decoder_create failed ({error})");
    }

    /// <summary>解一个包，返回采样数。data 为空表示丢包补偿。</summary>
    public unsafe int Decode(ReadOnlySpan<byte> data, Span<short> pcm)
    {
        if (_managed is not null)
        {
            try
            {
                return Math.Max(0, _managed.Decode(data, pcm, pcm.Length, false));
            }
            catch (Exception e) when (e is OpusException or ArgumentException or IndexOutOfRangeException)
            {
                // 坏包：和原生库返回负数一样当没解出来
                return 0;
            }
        }
        fixed (byte* input = data)
        fixed (short* output = pcm)
        {
            var samples = OpusNative.opus_decode(_handle, data.IsEmpty ? null : input, data.Length, output, pcm.Length, 0);
            return samples < 0 ? 0 : samples;
        }
    }

    /// <summary>清掉解码器状态（新的一轮发话从干净的状态开始，PLC 不会接上一轮的尾巴）。</summary>
    public void Reset()
    {
        if (_managed is not null)
            _managed.ResetState();
        else
            OpusNative.opus_decoder_ctl(_handle, OpusNative.ResetStateRequest);
    }

    public void Dispose()
    {
        (_managed as IDisposable)?.Dispose();
        if (_handle != IntPtr.Zero)
        {
            OpusNative.opus_decoder_destroy(_handle);
            _handle = IntPtr.Zero;
        }
    }
}
