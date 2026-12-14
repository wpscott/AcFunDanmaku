using AcFunDanmu;
using AcFunDanmu.Im.Basic;
using AcFunDanmu.Im.Cloud.Message;
using Google.Protobuf;
using Google.Protobuf.Reflection;
using System.IO.Compression;
using Xunit;

namespace AcFunDanmu.Tests;

/// <summary>
/// Pins the schema corrections so they cannot quietly revert when the models are regenerated.
/// </summary>
/// <remarks>
/// Each assertion pins a field number or type that the wire format requires. A regeneration from a stale
/// <c>.proto</c> changes them without any compiler error, so the tests are the only thing that notices.
/// </remarks>
public sealed class SchemaRegressionTests
{
    [Fact]
    public void RegisterResponseUsesTheLinkRevision()
    {
        // Field 9 is a float; the WebSocket endpoint list is field 11, which is what the gateway sends.
        Assert.Equal(9, RegisterResponse.FlowCostSampleRateFieldNumber);
        Assert.Equal(10, RegisterResponse.CommandSampleRateFieldNumber);
        Assert.Equal(11, RegisterResponse.AccessPointsConfigWsFieldNumber);

        var response = new RegisterResponse();
        Assert.Equal(0F, response.FlowCostSampleRate);
        Assert.Null(response.AccessPointsConfigWs);
    }

    [Fact]
    public void RegisterResponseStillExposesTheFieldsTheClientReads()
    {
        // The client consumes exactly these two, and both must keep their numbers across any schema change.
        Assert.Equal(2, RegisterResponse.SessKeyFieldNumber);
        Assert.Equal(3, RegisterResponse.InstanceIdFieldNumber);
    }

    [Fact]
    public void RedPacketUsesTheAndroidFieldOrder()
    {
        // The tree had `extra` at 3, so cover art parsed as a payload and `extra` was always null.
        Assert.Equal(3, RedPacket.CoverTextFieldNumber);
        Assert.Equal(4, RedPacket.AssignedUidFieldNumber);
        Assert.Equal(5, RedPacket.ExtraFieldNumber);

        var packet = new RedPacket { CoverText = ByteString.CopyFromUtf8("cover"), Extra = ByteString.CopyFromUtf8("x") };
        var roundTripped = RedPacket.Parser.ParseFrom(packet.ToByteArray());
        Assert.Equal("cover", roundTripped.CoverText.ToStringUtf8());
        Assert.Equal("x", roundTripped.Extra.ToStringUtf8());
    }

    [Fact]
    public void AndroidAdditionsKeepTheirFieldNumbers()
    {
        Assert.Equal(5, Image.OriginalImageFieldNumber);
        Assert.Equal(22, Media.UrlFieldNumber);
        Assert.Equal(3, ImcRecalledMessage.OperatorFieldNumber);
    }

    [Fact]
    public void ImcMessageTypeCoversTheAndroidValues()
    {
        // 10001 is still outside the enum on purpose: the IM client surfaces unknown content types instead
        // of dropping them, and that behaviour is covered by ImClientTests.
        Assert.Equal(16, (int)ImcMessageType.HtmlText);
        Assert.Equal(102, (int)ImcMessageType.TemplateMessagePlaceHolder);
        Assert.False(Enum.IsDefined(typeof(ImcMessageType), 10001));
    }

    [Fact]
    public void ChatEndKeepsFieldThree()
    {
        // The native client declares this field, so it belongs in the schema.
        Assert.Equal(3, CommonStateSignalChatEnd.BannedInfoFieldNumber);
        Assert.NotNull(CommonStateSignalChatEnd.Descriptor.FindFieldByNumber(3));
    }

    [Fact]
    public void StatusChangedUsesTheUnambiguousEnumName()
    {
        // Compile-time check: the generated member must exist under its real name.
        Assert.Equal(1, (int)ZtLiveScStatusChanged.Types.LiveStatusChangedType.LiveClosed);

        var changed = new ZtLiveScStatusChanged { Type = ZtLiveScStatusChanged.Types.LiveStatusChangedType.LiveBanned };
        Assert.Equal(ZtLiveScStatusChanged.Types.LiveStatusChangedType.LiveBanned,
            ZtLiveScStatusChanged.Parser.ParseFrom(changed.ToByteArray()).Type);
    }

    [Theory]
    [InlineData(typeof(ZtLiveCsHeartbeat), "ClientTimestampMs")]
    [InlineData(typeof(ZtLiveCsHeartbeat), "Sequence")]
    [InlineData(typeof(ZtLiveCsHeartbeatAck), "ServerTimestampMs")]
    [InlineData(typeof(ZtLiveCsCmdAck), "ErrorCode")]
    public void WireFieldsAreUnsignedWhereTheNativeClientSaysSo(Type message, string property)
    {
        var info = message.GetProperty(property);
        Assert.NotNull(info);
        Assert.Equal(typeof(ulong), info.PropertyType);
    }

    [Fact]
    public void HeartbeatRoundTripsALargeTimestamp()
    {
        // Values above long.MaxValue are the whole reason for the type change.
        var heartbeat = new ZtLiveCsHeartbeat { ClientTimestampMs = ulong.MaxValue, Sequence = 4000 };
        var parsed = ZtLiveCsHeartbeat.Parser.ParseFrom(heartbeat.ToByteArray());

        Assert.Equal(ulong.MaxValue, parsed.ClientTimestampMs);
        Assert.Equal(4000UL, parsed.Sequence);
    }
}

/// <summary>
/// Covers the decoder's failure paths, which produce null rather than throwing so one bad frame cannot end
/// the session.
/// </summary>
public sealed class DecoderFailureTests
{
    private static readonly byte[] Key =
    [
        0x00, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77,
        0x88, 0x99, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF,
    ];

    private static byte[] BuildFrame()
    {
        var payload = new DownstreamPayload
        {
            Command = "Push.ZtLiveInteractive.Message",
            SeqId = 1,
            PayloadData = ByteString.CopyFromUtf8("hello"),
        };

        var header = new PacketHeader
        {
            AppId = 13,
            Uid = 1,
            InstanceId = 1,
            DecodedPayloadLen = (uint)payload.CalculateSize(),
            EncryptionMode = PacketHeader.Types.EncryptionMode.KEncryptionSessionKey,
            SeqId = 1,
            Kpn = "ACFUN_APP",
        };

        return ClientUtils.EncodeFrame(header, payload, Key);
    }

    [Fact]
    public void CorruptedCiphertextDecodesToNullNotAnException()
    {
        var frame = BuildFrame();
        frame[^1] ^= 0xFF; // break the last ciphertext block, which holds the PKCS#7 padding

        var decoded = ClientUtils.Decode(DownstreamPayload.Parser, frame, Key, Key, out _);

        Assert.Null(decoded);
    }

    [Fact]
    public void WrongKeyDecodesToNullNotAnException()
    {
        var frame = BuildFrame();
        var wrongKey = new byte[16];

        var decoded = ClientUtils.Decode(DownstreamPayload.Parser, frame, wrongKey, wrongKey, out _);

        Assert.Null(decoded);
    }

    [Fact]
    public void TruncatedFrameDecodesToNull()
    {
        var empty = Array.Empty<byte>().AsSpan();
        Assert.Null(ClientUtils.Decode(DownstreamPayload.Parser, empty, Key, Key, out _));
    }

    [Fact]
    public void OversizedCompressedPayloadIsRejected()
    {
        // 12 MB of zeros compresses to a few kilobytes: without the cap this would inflate past the limit.
        var zeros = new byte[12 * 1024 * 1024];
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            gzip.Write(zeros);
        }

        var payload = ByteString.CopyFrom(compressed.ToArray());
        Assert.Throws<InvalidDataException>(() => ClientUtils.Decompress(payload));
    }

    [Fact]
    public void NormalCompressedPayloadStillDecompresses()
    {
        var original = ByteString.CopyFromUtf8(new string('a', 200_000));

        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            gzip.Write(original.Span);
        }

        var result = ClientUtils.Decompress(ByteString.CopyFrom(compressed.ToArray()));

        Assert.Equal(original, result);
    }
}
