using AcFunDanmu;
using AcFunDanmu.Im.Basic;
using Google.Protobuf;
using Xunit;

namespace AcFunDanmu.Tests;

/// <summary>
/// Allocation budgets for the two hot paths.
/// </summary>
/// <remarks>
/// The danmu path runs once per received frame and once per acknowledgement, so steady-state garbage here is
/// paid at the full message rate. The budgets are guard rails slightly above the current cost (encode ~700 B,
/// decode ~1,250 B), so a regression that reintroduces per-frame buffers fails the build.
/// </remarks>
public sealed class FrameAllocationTests
{
    private const int Iterations = 1000;

    private static readonly byte[] Key =
    [
        0x00, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77,
        0x88, 0x99, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF,
    ];

    [Fact]
    public void EncodeFrameStaysUnderTheAllocationBudget()
    {
        var (header, payload) = BuildMessage();
        var frame = ClientUtils.EncodeFrame(header, payload, Key);

        for (var i = 0; i < 100; i++) _ = ClientUtils.EncodeFrame(header, payload, Key);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < Iterations; i++) _ = ClientUtils.EncodeFrame(header, payload, Key);
        var perOperation = (GC.GetAllocatedBytesForCurrentThread() - before) / (double)Iterations;

        Assert.True(perOperation < 900,
            $"EncodeFrame allocates {perOperation:N1} bytes per frame (budget 900). " +
            $"Frame size {frame.Length} bytes.");
    }

    [Fact]
    public void DecodeStaysUnderTheAllocationBudget()
    {
        var (header, payload) = BuildMessage();
        var frame = ClientUtils.EncodeFrame(header, payload, Key);

        for (var i = 0; i < 100; i++) _ = ClientUtils.Decode(DownstreamPayload.Parser, frame, Key, Key, out _);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < Iterations; i++)
            _ = ClientUtils.Decode(DownstreamPayload.Parser, frame, Key, Key, out _);
        var perOperation = (GC.GetAllocatedBytesForCurrentThread() - before) / (double)Iterations;

        Assert.True(perOperation < 1500,
            $"Decode allocates {perOperation:N1} bytes per frame (budget 1500). " +
            $"Most of what remains is the parsed protobuf graph itself.");
    }

    [Fact]
    public void DecodeStillReturnsThePayload()
    {
        var (header, payload) = BuildMessage();
        var frame = ClientUtils.EncodeFrame(header, payload, Key);

        var decoded = ClientUtils.Decode(DownstreamPayload.Parser, frame, Key, Key, out var decodedHeader);

        Assert.NotNull(decoded);
        Assert.Equal(payload.Command, decoded.Command);
        Assert.Equal(payload.SeqId, decoded.SeqId);
        Assert.Equal(header.DecodedPayloadLen, decodedHeader.DecodedPayloadLen);
    }

    private static (PacketHeader Header, UpstreamPayload Payload) BuildMessage()
    {
        var comment = new CommonActionSignalComment
        {
            SendTimeMs = 1797027086843,
            Content = new string('x', 48),
            UserInfo = new ZtLiveUserInfo { Nickname = "someone-long-enough", UserId = 123456789 },
        };

        var payload = new UpstreamPayload
        {
            Command = "Push.ZtLiveInteractive.Message",
            SeqId = 12345,
            RetryCount = 1,
            SubBiz = "mainApp",
            PayloadData = comment.ToByteString(),
        };

        var header = new PacketHeader
        {
            AppId = 13,
            Uid = 311509,
            InstanceId = 42,
            SeqId = 12345,
            Kpn = "ACFUN_APP",
            EncryptionMode = PacketHeader.Types.EncryptionMode.KEncryptionSessionKey,
            DecodedPayloadLen = (uint)payload.CalculateSize(),
        };

        return (header, payload);
    }
}
