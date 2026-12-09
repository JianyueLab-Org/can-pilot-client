using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using CanClient.Core.Fsd;
using CanClient.Core.Net;
using CanClient.Core.Util;

namespace CanClient.Core.Voice;

/// <summary>发送链路的参数，设置一改就生效。</summary>
public sealed class VoiceOptions
{
    public volatile bool Denoise = true;
    /// <summary>麦克风增益（dB）。</summary>
    public double MicGainDb;
}

/// <summary>
/// 一条 Mumble 语音连接，加入机模选择的 TX 频道，另一电台用频道监听接收。
///
/// 频率到频道的换算是全网统一的约定，改了会同时打断飞行员、管制和 ATIS：
///     FREQ_{int(round(频率 * 1000)):06d}      125.400 → FREQ_125400
///
/// 几条规矩（都是 Python 版踩过的坑）：
///   - 重连有上限：连上过之后掉线，最多再试 3 次；"连上了"以 ServerSync 为准。
///     服务端对认证失败按 CID 限流，一个无限重连的僵尸能把账号的语音锁死。
///   - 被踢了（UserRemove 带 actor/reason/ban）就不连回去：同一账号在别处登录时，两边互相顶会
///     变成死循环，最后被 Murmur 按 autoban 封 IP。
///   - 切频道每秒比对一次目标和服务器上的实际位置，不靠一次性事件：掉线重连后服务器会把人放回
///     根频道，只比对本地记账的话就永远留在根频道里。
///   - 人在根频道就不发：频率频道永远是根的子频道，在根里说话是发给了根频道里的所有人。
///   - 监听的频道不自己建：Murmur 建临时频道会把创建者直接放进去，人一走、频道里没人就删，监听不算人。
///     替监听建频道会把人从 TX 频道拽走（TX 频道没人也跟着被删），再挪回去监听频道又没了，两边来回建、来回挪。
/// </summary>
public sealed class VoiceSession : IDisposable
{
    private static readonly Logger Log = Util.Log.For("voice");

    public const int ReconnectLimit = 3;
    private const double ReconnectInterval = 2.0;
    private const double ChannelTimeout = 5.0;
    private const double ChannelRetryInterval = 1.0;
    private const double RxTimeout = 0.5;
    private const double SequenceResetInterval = 5.0;
    private const uint RootChannel = 0;

    private readonly string _host;
    private readonly int _port;
    private readonly string _username;
    private readonly string _password;
    private readonly AudioEngine _audio;
    private readonly string _inputDevice;
    private readonly string _outputDevice;
    private readonly VoiceOptions _options;

    private readonly CancellationTokenSource _cts = new();
    private readonly AutoResetEvent _channelWanted = new(false);
    private readonly object _channelLock = new();
    // 守 _running/_stopped、DSP 状态、采集引用和后台线程的创建；关闭/join 音频时不持有
    private readonly object _captureLock = new();
    // 每个发话者一条接收流：抖动缓冲 + 自己的 Opus 解码器（PLC 要接着同一个解码器的状态）
    private readonly ConcurrentDictionary<uint, ReceiveStream> _streams = new();
    private Thread? _connectionThread;
    private Thread? _channelThread;
    private Thread? _rxThread;
    private Thread? _playoutThread;
    private volatile MumbleConnection? _connection;
    private volatile bool _running;
    private bool _stopped; // Protected by _captureLock; cancellation runs outside it.
    private volatile bool _kicked;
    private bool _established;
    private bool _wasDropped;
    private bool _captureAcquired;
    private string? _denial;
    private string _stuckReason = "";
    private double? _pending;
    private readonly object _listenerLock = new();
    private double? _pendingListener;
    private double? _com1;
    private double? _com2;
    private bool _com1Receive = true;
    private bool _com2Receive;
    private int _transmitRadio = 1;
    // 机模里两个电台的音量旋钮（0..1），接收到的语音按所在电台的音量缩放
    private double _com1Volume = 1.0;
    private double _com2Volume = 1.0;
    private readonly long[] _radioLastRx = new long[2];
    private readonly bool[] _radioReceiving = new bool[2];

    // 发送
    private OpusEncoder? _encoder;
    private Denoiser? _denoiser;
    private Limiter? _limiter;
    private volatile bool _transmitting;
    private bool _wasTransmitting;
    private ulong _sequence;
    private long _sequenceStart;
    private long _lastPacket;
    private int _sentFrames;
    private string _skipReason = "";

    // 接收
    private volatile IReadOnlyDictionary<string, bool> _rangePolicy = new Dictionary<string, bool>();
    private long _lastRx;
    private volatile bool _receiving;
    private string _talker = "";
    private readonly IpPreference _ipPreference;

    public VoiceSession(string host, int port, string username, string password, AudioEngine audio,
        string inputDevice, string outputDevice, VoiceOptions options, IpPreference ipPreference = IpPreference.Auto)
    {
        _host = host;
        _ipPreference = ipPreference;
        _port = port;
        _username = username;
        _password = password;
        _audio = audio;
        _inputDevice = inputDevice;
        _outputDevice = outputDevice;
        _options = options;
    }

    public event Action<LinkState, string>? StatusChanged;
    public event Action<bool>? TransmittingChanged;
    public event Action<bool>? ReceivingChanged;
    public event Action<int, bool>? RadioReceivingChanged;
    /// <summary>进了某个频率的频道（频率, 频道名）。</summary>
    public event Action<double, string>? ChannelChanged;
    /// <summary>IP 版本回退等提示。</summary>
    public event Action<string>? Notice;
    /// <summary>处理后的麦克风峰值（0..1），每帧一次。</summary>
    public event Action<double>? Level;

    public double? Frequency { get; private set; }
    public string? Channel { get; private set; }
    public bool GaveUp { get; private set; }
    public bool Transmitting => _transmitting;
    public bool Receiving => _receiving;
    public int TransmitRadio { get { lock (_listenerLock) return _transmitRadio; } }

    public bool Connected
    {
        get
        {
            var connection = _connection;
            return connection is { Synced: true } && _running;
        }
    }

    /// <summary>"UDP 23 ms" / "TCP 41 ms"，状态栏用。</summary>
    public string TransportDescription
    {
        get
        {
            var connection = _connection;
            if (connection is null)
                return "";
            return connection.UdpActive
                ? $"UDP {(connection.UdpPingCount > 0 ? connection.UdpPingAverage.ToString("F0") : "--")} ms"
                : $"TCP {(connection.TcpPingCount > 0 ? connection.TcpPingAverage.ToString("F0") : "--")} ms";
        }
    }

    public static string ChannelName(double frequencyMhz) =>
        "FREQ_" + ((int)Math.Round(frequencyMhz * 1000.0, MidpointRounding.ToEven)).ToString("D6", CultureInfo.InvariantCulture);

    private void Status(LinkState state, string message)
    {
        Log.Info($"{state}: {message}");
        try
        {
            StatusChanged?.Invoke(state, message);
        }
        catch (Exception e)
        {
            Log.Warning($"status callback raised: {e.Message}");
        }
    }

    // ---------- 生命周期 ----------

    public void Start()
    {
        lock (_captureLock)
        {
            if (_running || _stopped)
                return;
            _running = true;
        }
        Status(LinkState.Connecting, $"正在连接语音服务器 {_host} …");
        var captureAcquired = false;
        try
        {
            _audio.StartPlayback(_outputDevice);
            _audio.AcquireCapture(_inputDevice);
            captureAcquired = true;
            lock (_channelLock)
            {
                if (_running)
                    _encoder = new OpusEncoder();
            }
            lock (_captureLock)
            {
                if (_running)
                {
                    _captureAcquired = true;
                    captureAcquired = false; // Ownership transfers to Release.
                    _audio.FrameCaptured += OnFrame;
                }
            }
            if (captureAcquired)
            {
                captureAcquired = false;
                _audio.ReleaseCapture();
                return;
            }
        }
        catch (Exception e)
        {
            _running = false;
            if (captureAcquired)
                _audio.ReleaseCapture();
            Release();
            Status(LinkState.Error, $"打不开音频设备：{e.Message}");
            return;
        }

        // Start / Stop 都由线程池调度，可能交错：线程要么在 Stop 拿锁之前建好（Stop 会 join），
        // 要么 Stop 已经先停了，这里就不再建，免得停止后才连上的连接没人关
        lock (_captureLock)
        {
            if (!_running)
                return;
            _connectionThread = new Thread(ConnectionLoop) { IsBackground = true, Name = "mumble" };
            _connectionThread.Start();
            _channelThread = new Thread(ChannelLoop) { IsBackground = true, Name = "mumble-channel" };
            _channelThread.Start();
            _rxThread = new Thread(RxLoop) { IsBackground = true, Name = "mumble-rx" };
            _rxThread.Start();
            _playoutThread = new Thread(PlayoutLoop) { IsBackground = true, Name = "mumble-playout" };
            _playoutThread.Start();
        }
    }

    public void Stop() => Stop(LinkState.Stopped, "语音已断开");

    private void Stop(LinkState state, string message)
    {
        bool wasRunning;
        lock (_captureLock)
        {
            wasRunning = _running;
            _stopped = true;
            _running = false;
        }
        _cts.Cancel();
        _channelWanted.Set();
        _connection?.Close();
        foreach (var thread in new[] { _connectionThread, _channelThread, _rxThread, _playoutThread })
        {
            if (thread is not null && thread != Thread.CurrentThread && thread.IsAlive)
                thread.Join(TimeSpan.FromSeconds(2));
        }
        Release();
        if (wasRunning)
            Status(state, message);
    }

    private void Release()
    {
        bool releaseCapture;
        lock (_captureLock)
        {
            _audio.FrameCaptured -= OnFrame;
            releaseCapture = _captureAcquired;
            _captureAcquired = false;
            _denoiser?.Dispose();
            _denoiser = null;
            _limiter = null;
        }
        // Closing the last capture reference can join the callback thread.
        // That thread must be able to enter _captureLock and see !_running.
        if (releaseCapture)
            _audio.ReleaseCapture();
        lock (_channelLock)
        {
            _encoder?.Dispose();
            _encoder = null;
        }
        foreach (var stream in _streams.Values)
            stream.Dispose();
        _streams.Clear();
        if (_transmitting)
        {
            _transmitting = false;
            TransmittingChanged?.Invoke(false);
        }
        if (_receiving)
        {
            _receiving = false;
            ReceivingChanged?.Invoke(false);
        }
        lock (_radioReceiving)
        {
            for (var i = 0; i < 2; i++)
            {
                _radioLastRx[i] = 0;
                if (!_radioReceiving[i])
                    continue;
                _radioReceiving[i] = false;
                RadioReceivingChanged?.Invoke(i + 1, false);
            }
        }
    }

    public void Dispose() => Stop();

    // ---------- 连接 ----------

    private void ConnectionLoop()
    {
        var attempts = 0;
        while (_running)
        {
            if (_kicked)
                return;
            if (_established)
            {
                if (attempts >= ReconnectLimit)
                {
                    GaveUp = true;
                    Log.Warning($"{attempts} reconnect attempts after the drop all failed, giving up");
                    ThreadPool.QueueUserWorkItem(_ => Stop(LinkState.Offline, $"掉线后重连 {ReconnectLimit} 次都没成功，语音已下线"));
                    return;
                }
                attempts++;
                Status(LinkState.Reconnecting, $"语音连接断开，正在重连（{attempts}/{ReconnectLimit}）");
            }

            var connection = new MumbleConnection(_host, _port, _username, _password, _ipPreference);
            connection.Notice += message => Notice?.Invoke(message);
            connection.Connected += () =>
            {
                // 计数只在这里清零：TLS 建好、Authenticate 发出去不代表认证通过
                attempts = 0;
                var first = !_established;
                _established = true;
                if (first)
                    Status(LinkState.Online, $"语音已连接（{_username}）");
                else if (_wasDropped)
                {
                    _wasDropped = false;
                    Status(LinkState.Online, $"语音已重连（{_username}）");
                }
                _channelWanted.Set();
            };
            connection.ChannelAdded += () => _channelWanted.Set();
            connection.PermissionDenied += OnPermissionDenied;
            connection.UserRemoved += (session, kicked, reason) => OnUserRemoved(connection, session, kicked, reason);
            connection.AudioReceived += OnAudio;
            _connection = connection;

            try
            {
                connection.Run(_cts.Token);
            }
            catch (CertificatePinException e)
            {
                ThreadPool.QueueUserWorkItem(_ => Stop(LinkState.Error, e.Message));
                return;
            }
            catch (MumbleRejectedException e)
            {
                if (!_established)
                {
                    ThreadPool.QueueUserWorkItem(_ => Stop(LinkState.Error, $"语音服务器拒绝了 {_username}（{e.Message}）"));
                    return;
                }
                Log.Warning($"the server rejected the reconnection: {e.Message}");
            }
            catch (Exception e) when (e is not ThreadInterruptedException)
            {
                var inner = e is AggregateException { InnerException: { } i } ? i : e;
                if (!_established && _running)
                {
                    ThreadPool.QueueUserWorkItem(_ => Stop(LinkState.Error, $"语音服务器连接失败：{inner.Message}"));
                    return;
                }
                Log.Info($"voice connection attempt failed: {inner.Message}");
            }
            finally
            {
                connection.Dispose();
                _connection = null;
            }

            if (!_running || _kicked)
                return;
            if (!_established)
            {
                ThreadPool.QueueUserWorkItem(_ => Stop(LinkState.Error, "语音服务器断开了连接"));
                return;
            }
            if (!_wasDropped)
            {
                _wasDropped = true;
                Log.Warning($"voice connection dropped, reconnecting (up to {ReconnectLimit} attempts)");
                Status(LinkState.Reconnecting, $"语音连接断开，正在重连（最多 {ReconnectLimit} 次）");
            }
            Frequency = null;
            Channel = null;
            if (_cts.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(ReconnectInterval)))
                return;
        }
    }

    private void OnPermissionDenied(string kind, string reason)
    {
        var text = kind switch
        {
            "Permission" => "没有权限（建频率频道要根频道的 MakeTempChannel，进频道要 Enter）",
            "ChannelName" => "频道名不合服务器的规矩",
            "NestingLimit" => "频道层级超过了服务器上限",
            "ChannelCountLimit" => "服务器上的频道数已达上限",
            "UserListenerLimit" => "服务器限制了每个用户能监听的频道数",
            "ChannelListenerLimit" => "服务器限制了这个频道的监听人数",
            _ => $"服务器拒绝了操作：{kind}"
        };
        if (reason.Length > 0)
            text = $"{text}（{reason}）";
        _denial = text;
        NoteStuck(text);
        Status(LinkState.Denied, text);
    }

    private void OnUserRemoved(MumbleConnection connection, uint session, bool kicked, string reason)
    {
        if (connection.MySession != session || !kicked)
            return;
        _kicked = true;
        Log.Warning($"kicked by the server: {(reason.Length > 0 ? reason : "no reason given")}");
        var why = reason.Length > 0 ? reason : "账号可能在其他位置登录了";
        ThreadPool.QueueUserWorkItem(_ => Stop(LinkState.Offline, $"被服务器断开：{why}。不会自动重连。"));
    }

    // ---------- 频率 ----------

    /// <summary>单频兼容入口（观察员/旧调用方）。真正的切换在工作线程上。</summary>
    public void SetFrequency(double? frequency)
    {
        if (frequency is null)
            return;
        SetRadios(frequency, true, null, false, 1);
    }

    /// <summary>
    /// 一次同步两个电台和互斥的 TX 选择。无 TX 时保留接收，禁止发话。
    /// 选为发话的电台一定也在接收：真实音频面板选 MIC 时会连带选上这一路的接收，
    /// 很多机模却只改 COM TRANSMIT 不改 COM RECEIVE，不补上的话切到 COM2 发话就听不到 COM2 了。
    /// </summary>
    public void SetRadios(double? com1, bool receive1, double? com2, bool receive2, int transmitRadio)
    {
        com1 = Sim.SimConnection.Frequency(com1);
        com2 = Sim.SimConnection.Frequency(com2);
        transmitRadio = transmitRadio is 1 or 2 ? transmitRadio : 0;
        receive1 |= transmitRadio == 1;
        receive2 |= transmitRadio == 2;
        lock (_listenerLock)
        {
            if (_com1 == com1 && _com2 == com2 && _com1Receive == receive1 &&
                _com2Receive == receive2 && _transmitRadio == transmitRadio)
                return;
            _com1 = com1;
            _com2 = com2;
            _com1Receive = receive1;
            _com2Receive = receive2;
            _transmitRadio = transmitRadio;
            var primary = transmitRadio == 2 ? 2 : transmitRadio == 1 ? 1
                : receive1 && com1 is not null ? 1 : 2;
            _pending = primary == 1 ? com1 : com2;
            _pendingListener = primary == 1 ? receive2 ? com2 : null : receive1 ? com1 : null;
            Log.Info($"radios: COM1={com1?.ToString("F3", CultureInfo.InvariantCulture) ?? "off"} RX={receive1}; " +
                     $"COM2={com2?.ToString("F3", CultureInfo.InvariantCulture) ?? "off"} RX={receive2}; TX=COM{transmitRadio}");
        }
        _channelWanted.Set();
    }

    /// <summary>两个电台的音量（0..1），null 当满音量。只影响接收到的语音，不影响提示音。</summary>
    public void SetRadioVolumes(double? com1, double? com2)
    {
        lock (_listenerLock)
        {
            _com1Volume = Math.Clamp(com1 ?? 1.0, 0.0, 1.0);
            _com2Volume = Math.Clamp(com2 ?? 1.0, 0.0, 1.0);
        }
    }

    /// <summary>某一帧语音该用多大音量：两个电台都在收这一路时取大的那个。</summary>
    internal static double ReceiveGain(bool com1, double volume1, bool com2, double volume2) =>
        Math.Max(com1 ? volume1 : 0.0, com2 ? volume2 : 0.0);

    /// <summary>
    /// 监听频道只挂已经存在的。频道还没有就先不听，等别人进来建好了（新频道一出现就会唤醒循环）再挂上。
    /// </summary>
    private void SyncListener(MumbleConnection connection)
    {
        double? target;
        lock (_listenerLock)
            target = _pendingListener;
        var channel = target is { } frequency ? connection.FindChannel(ChannelName(frequency)) : null;
        connection.SetListeningChannels(channel is not null && channel.Id != connection.Myself?.ChannelId
            ? [channel.Id] : []);
    }

    private void NoteStuck(string reason)
    {
        if (reason == _stuckReason)
            return;
        _stuckReason = reason;
        Log.Warning($"still not in the frequency channel: {reason}");
    }

    private void ChannelLoop()
    {
        while (_running)
        {
            _channelWanted.WaitOne(TimeSpan.FromSeconds(ChannelRetryInterval));
            if (!_running)
                break;
            var connection = _connection;
            if (connection is not { Synced: true })
            {
                NoteStuck("the voice server is not connected yet");
                continue;
            }
            try
            {
                double? target;
                lock (_listenerLock)
                    target = _pending;
                if (target is not null)
                {
                    if (!InExpectedChannel(connection))
                    {
                        Frequency = null;
                        Channel = null;
                    }
                    SwitchChannel(connection, target.Value);
                }
                SyncListener(connection);
            }
            catch (Exception e)
            {
                Log.Warning($"channel switch raised: {e.Message}");
            }
        }
    }

    private bool InExpectedChannel(MumbleConnection connection)
    {
        if (Channel is null)
            return false;
        var channel = connection.FindChannel(Channel);
        var myself = connection.Myself;
        return channel is not null && myself is not null && myself.ChannelId == channel.Id;
    }

    private void SwitchChannel(MumbleConnection connection, double frequency)
    {
        lock (_channelLock)
        {
            if (frequency == Frequency)
                return;
            var name = ChannelName(frequency);
            for (var attempt = 1; ; attempt++)
            {
                var channel = connection.FindChannel(name);
                if (channel is null)
                {
                    // 建临时频道时服务器会直接把创建者放进去，不用再挪
                    Log.Info($"channel {name} does not exist, creating a temporary one");
                    _denial = null;
                    connection.CreateChannel(name);
                    channel = WaitForChannel(connection, name);
                }
                if (channel is null)
                {
                    Log.Warning($"channel {name} did not appear within {ChannelTimeout:F0} s of being created, retrying");
                    Diagnose(connection, name);
                    return;
                }
                var myself = connection.Myself;
                if (myself is null)
                {
                    Log.Warning($"myself is still unknown, skipping the switch to {name} this round");
                    return;
                }
                if (myself.ChannelId == channel.Id || (connection.MoveTo(channel.Id) && WaitUntilIn(connection, name, channel.Id)))
                    break;
                // 临时频道里的人走光了服务器就删掉它，挪人请求落空。重建一次，别对着已删的频道反复挪。
                if (attempt == 1 && connection.FindChannel(name)?.Id != channel.Id)
                {
                    Log.Info($"channel {name} was removed before the move took effect, recreating it");
                    continue;
                }
                Log.Warning($"sent the request to join {name} but it did not take effect within {ChannelTimeout:F0} s, will retry");
                Diagnose(connection, name);
                return;
            }
            Frequency = frequency;
            Channel = name;
            _stuckReason = "";
            Log.Info($"switched to {name} ({frequency:F3} MHz)");
            ChannelChanged?.Invoke(frequency, name);
        }
    }

    private MumbleChannel? WaitForChannel(MumbleConnection connection, string name)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed.TotalSeconds < ChannelTimeout && _running)
        {
            if (_denial is not null)
            {
                Log.Warning($"the server refused while waiting for {name}: {_denial}");
                return null;
            }
            var channel = connection.FindChannel(name);
            if (channel is not null)
            {
                Log.Info($"channel {name} appeared after {stopwatch.Elapsed.TotalSeconds:F1} s (id={channel.Id})");
                return channel;
            }
            Thread.Sleep(100);
        }
        return connection.FindChannel(name);
    }

    private bool WaitUntilIn(MumbleConnection connection, string name, uint channelId)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed.TotalSeconds < ChannelTimeout && _running)
        {
            if (connection.Myself?.ChannelId == channelId)
                return true;
            if (connection.FindChannel(name)?.Id != channelId)
                return false;
            Thread.Sleep(100);
        }
        return false;
    }

    private static void Diagnose(MumbleConnection connection, string name)
    {
        var myself = connection.Myself;
        var channels = connection.Channels;
        Log.Warning($"diagnosis: target={name} my session={connection.MySession} my channel={myself?.ChannelId} " +
                    $"channel table={channels.Count} entries target present={channels.Any(c => c.Name == name)}");
    }

    // ---------- 发送 ----------

    /// <summary>PTT。界面和快捷键都走这里。</summary>
    public void SetTransmitting(bool value)
    {
        if (value == _transmitting)
            return;
        _transmitting = value;
        if (value)
        {
            _sentFrames = 0;
            _skipReason = "";
            Log.Info($"PTT down: channel {Channel ?? "(none)"}, frequency {Frequency?.ToString("F3") ?? "(none)"}");
        }
        else if (_sentFrames > 0)
            Log.Info($"PTT up, sent {_sentFrames} frames (about {_sentFrames * 0.02:F1} s)");
        else
            Log.Warning($"PTT up but not a single frame was sent: {(_skipReason.Length > 0 ? _skipReason : "reason unknown")}");
        TransmittingChanged?.Invoke(value);
    }

    private void Skip(string reason)
    {
        if (reason == _skipReason)
            return;
        _skipReason = reason;
        Log.Debug($"not transmitting for now: {reason}");
    }

    /// <summary>一帧麦克风数据：降噪 → 增益 → 限幅 → Opus → 发出去。采集线程上调。</summary>
    private void OnFrame(short[] frame)
    {
        var samples = frame;
        double peak;
        lock (_captureLock)
        {
            if (!_running)
                return;
            if (_options.Denoise && Denoiser.Available)
            {
                _denoiser ??= new Denoiser(AudioEngine.SampleRate);
                _denoiser.Process(samples);
            }
            _limiter ??= new Limiter(AudioEngine.SampleRate);
            _limiter.Process(samples, MicGain.DbToLinear(_options.MicGainDb));
            peak = MicGain.Peak(samples);
        }
        Level?.Invoke(peak);

        var transmitting = _transmitting;
        if (!transmitting)
        {
            if (_wasTransmitting)
            {
                // 松开 PTT：补一个结束包，对面立刻停止播放
                _wasTransmitting = false;
                SendFrame(new short[AudioEngine.FrameSamples], terminator: true);
            }
            return;
        }

        var connection = _connection;
        if (connection is not { Synced: true })
        {
            Skip("语音服务器未连接");
            return;
        }
        var myself = connection.Myself;
        if (myself is null)
        {
            Skip("服务器还没回报我们自己的用户信息");
            return;
        }
        if (myself.ChannelId is null)
        {
            Skip("还没有进入任何频道");
            return;
        }
        if (myself.ChannelId == RootChannel)
        {
            Skip("还留在根频道（频率频道没切成功），发出去没人听得到");
            return;
        }
        lock (_listenerLock)
        {
            if (_transmitRadio == 0 || _pending is null || Frequency != _pending || !InExpectedChannel(connection))
            {
                Skip("TX 电台未选择或频率尚未同步");
                return;
            }
        }

        if (!_wasTransmitting)
        {
            // 新的一段话：按 pymumble 的规矩接上帧号（停顿超过 5 秒从 0 开始）
            _wasTransmitting = true;
            var now = Stopwatch.GetTimestamp();
            if (_lastPacket == 0 || Stopwatch.GetElapsedTime(_lastPacket).TotalSeconds > SequenceResetInterval)
            {
                _sequenceStart = now;
                _sequence = 0;
            }
            else
                _sequence = (ulong)(Stopwatch.GetElapsedTime(_sequenceStart).TotalSeconds / 0.01);
        }
        if (SendFrame(samples, terminator: false))
            _sentFrames++;
    }

    private bool SendFrame(short[] samples, bool terminator)
    {
        var connection = _connection;
        if (connection is not { Synced: true })
            return false;
        byte[] opus;
        lock (_channelLock)
        {
            if (_encoder is null)
                return false;
            lock (_listenerLock)
            {
                if (_transmitRadio == 0 || _pending is null || Frequency != _pending || !InExpectedChannel(connection))
                    return false;
            }
            _encoder.Bitrate = connection.EncoderBitrate();
            opus = _encoder.Encode(samples);
            try
            {
                connection.SendAudio(opus, _sequence, terminator);
                _sequence += 2;     // 一帧 20 ms，帧号按 10 ms 计
                _lastPacket = Stopwatch.GetTimestamp();
                return true;
            }
            catch (Exception e)
            {
                Skip($"发送失败：{e.Message}");
                return false;
            }
        }
    }

    // ---------- 接收 ----------

    /// <summary>
    /// 距离音频范围的完整快照（CID → 是否放行），整体替换。Mumble 用户名就是 CID；
    /// 明确 false 的来源在解码前丢掉，不播放、不亮接收灯；不在快照里的默认放行。
    /// </summary>
    public void SetRangePolicy(IReadOnlyDictionary<string, bool> policy) => _rangePolicy = policy;

    /// <summary>
    /// 网络线程：收到一个语音包。范围过滤和"两个电台都没在收这个频道"在这里就丢掉；
    /// 其余的进这个人的抖动缓冲，等 <see cref="PlayoutLoop"/> 到期再解码播放。
    /// </summary>
    private void OnAudio(uint session, ulong frameNumber, byte[] opus, bool terminator, uint context)
    {
        var connection = _connection;
        if (connection is null || session == connection.MySession)
            return;
        if (connection.User(session)?.Name is { } cid && _rangePolicy.TryGetValue(cid, out var allow) && !allow)
            return;
        if (!Route(context, out _, out _, out _))
            return;
        try
        {
            _streams.GetOrAdd(session, _ => new ReceiveStream())
                .Put(opus, frameNumber, context, terminator, Stopwatch.GetElapsedTime(0).TotalSeconds);
        }
        catch (Exception e)
        {
            Log.Warning($"failed to buffer the received audio: {e.Message}");
        }
    }

    /// <summary>这个 context 的语音该进哪个电台、按多大音量。两个电台都不收返回 false。</summary>
    private bool Route(uint context, out bool com1, out bool com2, out double gain)
    {
        lock (_listenerLock)
        {
            // Mumble 服务器已经按频道和 listener 权限过滤了下发的语音。不要再用本地
            // UserState 里的发送者频道做二次过滤：UserState 是增量同步的，刚收到语音时
            // 可能还没有该用户的频道状态，或者状态仍是旧频道，这会把有效 RX 包静默丢掉。
            // 普通语音属于当前 TX 频道；context=3 则是通过频道监听器收到的语音。
            var channel = context == 3 ? _pendingListener : Frequency;
            com1 = _com1Receive && _com1 is not null && channel == _com1;
            com2 = _com2Receive && _com2 is not null && channel == _com2;
            gain = ReceiveGain(com1, _com1Volume, com2, _com2Volume);
        }
        return com1 || com2;
    }

    /// <summary>
    /// 播放线程：每 5 ms 把各人到期的包解出来（缺包用 PLC 补），交给混音器。解码不在声卡回调里做，
    /// 声卡回调（<see cref="RxMixer"/>）照旧只拿现成的 PCM。
    /// </summary>
    private void PlayoutLoop()
    {
        while (_running)
        {
            Thread.Sleep(5);
            var now = Stopwatch.GetElapsedTime(0).TotalSeconds;
            foreach (var (session, stream) in _streams)
            {
                List<PlayoutChunk> chunks;
                try
                {
                    chunks = stream.Playout(now);
                }
                catch (Exception e)
                {
                    Log.Warning($"failed to decode the received audio: {e.Message}");
                    continue;
                }
                foreach (var chunk in chunks)
                    Deliver(session, chunk);
            }
        }
    }

    private void Deliver(uint session, PlayoutChunk chunk)
    {
        var connection = _connection;
        if (connection is null)
            return;
        if (chunk.Pcm.Length == 0)
        {
            // 空的停话标记：不亮 RX 灯、不出声，只给已经排进混音器的尾巴淡出
            if (chunk.Ending)
                _audio.FadeOut(session);
            return;
        }
        // 到期时再按当前的电台设置分一次：缓冲的这几十毫秒里换了频率、关了接收，就不再播
        if (!Route(chunk.Context, out var com1, out var com2, out var gain))
            return;
        try
        {
            Interlocked.Exchange(ref _lastRx, Stopwatch.GetTimestamp());
            lock (_radioReceiving)
            {
                for (var i = 0; i < 2; i++)
                {
                    var active = i == 0 ? com1 : com2;
                    if (!active)
                        continue;
                    _radioLastRx[i] = Stopwatch.GetTimestamp();
                    if (_radioReceiving[i])
                        continue;
                    _radioReceiving[i] = true;
                    RadioReceivingChanged?.Invoke(i + 1, true);
                }
            }
            if (!_receiving)
            {
                _receiving = true;
                _talker = connection.User(session)?.Name ?? session.ToString();
                Log.Debug("receiving audio");
                ReceivingChanged?.Invoke(true);
            }
            if (gain <= 0.0)
                return;   // 机模里把这个电台的音量拧到底了：照样亮 RX 灯，但不出声
            if (gain < 0.999)
                Scale(chunk.Pcm, gain);
            _audio.Play(session, chunk.Pcm);
        }
        catch (Exception e)
        {
            Log.Warning($"failed to play the received audio: {e.Message}");
        }
    }

    internal static void Scale(Span<short> pcm, double gain)
    {
        for (var i = 0; i < pcm.Length; i++)
            pcm[i] = (short)Math.Round(pcm[i] * gain);
    }

    private void RxLoop()
    {
        while (_running)
        {
            Thread.Sleep(50);
            lock (_radioReceiving)
            {
                for (var i = 0; i < 2; i++)
                {
                    if (!_radioReceiving[i] || Stopwatch.GetElapsedTime(_radioLastRx[i]).TotalSeconds <= RxTimeout)
                        continue;
                    _radioReceiving[i] = false;
                    RadioReceivingChanged?.Invoke(i + 1, false);
                }
            }
            if (!_receiving)
                continue;
            var last = Interlocked.Read(ref _lastRx);
            if (Stopwatch.GetElapsedTime(last).TotalSeconds > RxTimeout)
            {
                _receiving = false;
                Log.Debug("audio reception stopped");
                ReceivingChanged?.Invoke(false);
            }
        }
    }
}
