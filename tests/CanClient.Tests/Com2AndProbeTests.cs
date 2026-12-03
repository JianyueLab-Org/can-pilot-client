using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using CanClient.Core.Net;
using CanClient.Core.Sim;
using CanClient.Core.Voice;

namespace CanClient.Tests;

public class Com2AndProbeTests
{
    private static T Field<T>(VoiceSession voice, string name) =>
        (T)typeof(VoiceSession).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(voice)!;

    [Fact]
    public void TransmitRadioIsAlwaysReceived()
    {
        using var audio = new AudioEngine();
        using var voice = new VoiceSession("localhost", 64738, "test", "", audio, "", "", new VoiceOptions());
        // 机模只改了 COM TRANSMIT:2，没改 COM RECEIVE:2
        voice.SetRadios(121.8, true, 125.4, false, 2);
        Assert.True(Field<bool>(voice, "_com2Receive"));
        Assert.Equal(125.4, Field<double?>(voice, "_pending"));
        Assert.Equal(121.8, Field<double?>(voice, "_pendingListener"));

        voice.SetRadios(121.8, false, 125.4, false, 1);
        Assert.True(Field<bool>(voice, "_com1Receive"));
        Assert.False(Field<bool>(voice, "_com2Receive"));
        Assert.Null(Field<double?>(voice, "_pendingListener"));
    }

    [Theory]
    [InlineData(true, 0.5, false, 0.9, 0.5)]
    [InlineData(false, 0.5, true, 0.9, 0.9)]
    [InlineData(true, 0.3, true, 0.7, 0.7)]
    [InlineData(false, 1.0, false, 1.0, 0.0)]
    public void ReceiveGainFollowsTheRadiosThatHearIt(bool com1, double v1, bool com2, double v2, double expected) =>
        Assert.Equal(expected, VoiceSession.ReceiveGain(com1, v1, com2, v2), 6);

    [Fact]
    public void ScaleAppliesGain()
    {
        short[] pcm = [1000, -2000, short.MaxValue];
        VoiceSession.Scale(pcm, 0.5);
        Assert.Equal(new short[] { 500, -1000, 16384 }, pcm);
    }

    [Fact]
    public void MsfsComVolumeIsReadAsFraction()
    {
        var state = SimConnection.BuildState(new Dictionary<string, double> { ["com1vol"] = 80, ["com2vol"] = 150 }, "MSFS");
        Assert.Equal(0.8, state.Com1Volume!.Value, 6);
        Assert.Equal(1.0, state.Com2Volume);
        var missing = SimConnection.BuildState(new Dictionary<string, double>(), "MSFS");
        Assert.Null(missing.Com1Volume);
        Assert.Null(missing.Com2Volume);
    }

    [Fact]
    public void XPlaneComVolumeIsRead()
    {
        var state = XPlaneConnection.BuildState(new Dictionary<string, double> { ["com1vol"] = 0.25, ["com2vol"] = 0 });
        Assert.Equal(0.25, state.Com1Volume);
        Assert.Equal(0.0, state.Com2Volume);
    }

    [Fact]
    public void MumblePingRoundTrips()
    {
        var request = ConnectionProbe.MumblePingRequest(0x0102030405060708);
        Assert.Equal(12, request.Length);
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32BigEndian(request));
        var reply = new byte[24];
        BinaryPrimitives.WriteUInt32BigEndian(reply, 0x00010500);
        request.AsSpan(4, 8).CopyTo(reply.AsSpan(4));
        BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(12), 7);
        BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(16), 100);
        var parsed = ConnectionProbe.ParseMumblePingReply(reply);
        Assert.NotNull(parsed);
        Assert.Equal(0x0102030405060708ul, parsed.Value.Ident);
        Assert.Equal("1.5.0", parsed.Value.Version);
        Assert.Equal(7u, parsed.Value.Users);
        Assert.Null(ConnectionProbe.ParseMumblePingReply(new byte[10]));
    }

    [Fact]
    public void GradesFromLatencyJitterAndLoss()
    {
        Assert.Equal("优", ConnectionProbe.Summarize("x", "e", 4, [20, 22, 21, 20]).Grade);
        Assert.Equal("良", ConnectionProbe.Summarize("x", "e", 4, [100, 101, 99, 100]).Grade);
        Assert.Equal("一般", ConnectionProbe.Summarize("x", "e", 20, Enumerable.Repeat(20.0, 19).ToList()).Grade);
        Assert.Equal("差", ConnectionProbe.Summarize("x", "e", 2, [20]).Grade);
        Assert.Equal("不通", ConnectionProbe.Summarize("x", "e", 3, []).Grade);
        Assert.Equal(10, ConnectionProbe.Summarize("x", "e", 3, [10, 20, 30]).Jitter);
    }

    [Fact]
    public async Task UdpProbeMeasuresAFakeMumbleServer()
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)server.Client.LocalEndPoint!).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var echo = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                UdpReceiveResult r;
                try { r = await server.ReceiveAsync(cts.Token); }
                catch (OperationCanceledException) { return; }
                var reply = new byte[24];
                BinaryPrimitives.WriteUInt32BigEndian(reply, 0x00010500);
                r.Buffer.AsSpan(4, 8).CopyTo(reply.AsSpan(4));
                await server.SendAsync(reply, r.RemoteEndPoint);
            }
        });
        var result = await ConnectionProbe.MumbleUdpAsync("127.0.0.1", port, IpPreference.Auto, 5, cts.Token);
        cts.Cancel();
        await echo;
        Assert.Equal(5, result.Received);
        Assert.Contains("Mumble 1.5.0", result.Extra);
    }

    [Fact]
    public async Task TcpProbeMeasuresConnectsAndReportsRefusal()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            var ok = await ConnectionProbe.TcpAsync("FSD", "127.0.0.1", port, IpPreference.Auto, 2, CancellationToken.None);
            Assert.Equal(2, ok.Received);
        }
        finally
        {
            listener.Stop();
        }
        var refused = await ConnectionProbe.TcpAsync("FSD", "127.0.0.1", port, IpPreference.Auto, 1, CancellationToken.None);
        Assert.Equal(0, refused.Received);
        Assert.Equal("不通", refused.Grade);
    }
}
