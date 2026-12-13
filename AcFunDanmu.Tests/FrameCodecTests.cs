using AcFunDanmu.Im.Basic;
using Google.Protobuf;
using System.Buffers.Binary;
using Xunit;

namespace AcFunDanmu.Tests;

/// <summary>
/// Wire-format tests for the 12-byte danmu frame header and the AES envelope around the payload.
/// </summary>
/// <remarks>
/// The byte order here is not a preference. AcFun's own ImSdk writes the header with
/// <c>DataView.setUint16/setUint32</c> and never passes the <c>littleEndian</c> flag, so every field is
/// big-endian; the same layout is visible in the captures shipped with this repo
/// (<c>ab cd 00 01 | 00 00 01 29 | 00 00 00 70</c>, where 12 + 297 + 112 = 421 = the frame length).
/// A little-endian writer produced frames no server could parse, so these tests exist to keep it that way.
/// </remarks>
public sealed class FrameCodecTests
{
    /// <summary>Deterministic AES-128 key; the real one is the base64-decoded <c>ssecurity</c> token.</summary>
    private static readonly byte[] Key =
    [
        0x00, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77,
        0x88, 0x99, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF,
    ];

    private const int HeaderOffset = 12;
    private const uint FrameMagic = 0xABCD0001;

    [Fact]
    public void EncodeFrame_WritesTheHeaderBigEndian()
    {
        var frame = BuildEncryptedFrame("Basic.Ping", 7);

        Assert.Equal(new byte[] { 0xAB, 0xCD, 0x00, 0x01 }, frame[..4]);

        var headerLength = BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(4));
        var payloadLength = BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(8));

        Assert.InRange(headerLength, 1, frame.Length);
        Assert.InRange(payloadLength, 0, frame.Length);
        Assert.Equal(frame.Length, HeaderOffset + headerLength + payloadLength);

        // The regression this guards: read little-endian, the same bytes yield a wildly different length.
        Assert.NotEqual(headerLength, BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(4)));
    }

    [Fact]
    public void Decode_RoundTripsAFrameProducedByEncodeFrame()
    {
        var frame = BuildEncryptedFrame("Basic.Ping", 7);

        var payload = ClientUtils.Decode(DownstreamPayload.Parser, frame, Key, Key, out var header);

        Assert.NotNull(payload);
        Assert.Equal("Basic.Ping", payload.Command);
        Assert.Equal(7, payload.SeqId);
        Assert.True(header.DecodedPayloadLen > 0);
    }

    [Fact]
    public void Decode_RejectsBadMagic()
    {
        var frame = BuildPlainFrame();
        Assert.NotNull(ClientUtils.Decode(DownstreamPayload.Parser, frame, Key, Key, out _));

        frame[0] = 0x01;
        Assert.Null(ClientUtils.Decode(DownstreamPayload.Parser, frame, Key, Key, out _));
    }

    [Fact]
    public void Decode_RejectsTruncatedFrame()
    {
        Assert.Null(ClientUtils.Decode(DownstreamPayload.Parser, new byte[11], Key, Key, out _));
        Assert.Null(ClientUtils.Decode(DownstreamPayload.Parser, [], Key, Key, out _));
    }

    [Fact]
    public void Decode_RejectsDeclaredLengthBeyondBuffer()
    {
        var frame = BuildPlainFrame();

        // Claim a payload far larger than the frame carries.
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(8), 1 << 20);

        Assert.Null(ClientUtils.Decode(DownstreamPayload.Parser, frame, Key, Key, out _));
    }

    [Fact]
    public void Decode_RejectsNegativeLength()
    {
        var frame = BuildPlainFrame();

        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4), -1);

        Assert.Null(ClientUtils.Decode(DownstreamPayload.Parser, frame, Key, Key, out _));
    }

    [Fact]
    public void Decode_RejectsLittleEndianLengths()
    {
        var frame = BuildPlainFrame();

        // The exact shape of the regression that broke every frame: same values, wrong byte order.
        var headerLength = BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(4));
        var payloadLength = BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), headerLength);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(8), payloadLength);

        Assert.Null(ClientUtils.Decode(DownstreamPayload.Parser, frame, Key, Key, out _));
    }

    [Fact]
    public void Decode_RejectsEncryptedPayloadShorterThanAnIv()
    {
        // Declares a service-token body but carries only 8 bytes — not even a 16-byte IV.
        var header = new PacketHeader
        {
            AppId = 13,
            EncryptionMode = PacketHeader.Types.EncryptionMode.KEncryptionServiceToken,
            DecodedPayloadLen = 8,
        };

        var headerBytes = header.ToByteArray();
        var frame = new byte[HeaderOffset + headerBytes.Length + 8];
        BinaryPrimitives.WriteUInt32BigEndian(frame, FrameMagic);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4), headerBytes.Length);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(8), 8);
        headerBytes.CopyTo(frame.AsSpan(HeaderOffset));

        Assert.Null(ClientUtils.Decode(DownstreamPayload.Parser, frame, Key, Key, out _));
    }

    /// <summary>Builds a valid, unencrypted frame carrying a small <see cref="DownstreamPayload"/>.</summary>
    private static byte[] BuildPlainFrame()
    {
        var payload = new DownstreamPayload { Command = "Basic.Ping", SeqId = 1 };
        var body = payload.ToByteArray();

        var header = new PacketHeader
        {
            AppId = 13,
            EncryptionMode = PacketHeader.Types.EncryptionMode.KEncryptionNone,
            DecodedPayloadLen = (uint)body.Length,
        };

        var headerBytes = header.ToByteArray();
        var frame = new byte[HeaderOffset + headerBytes.Length + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame, FrameMagic);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4), headerBytes.Length);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(8), body.Length);
        headerBytes.CopyTo(frame.AsSpan(HeaderOffset));
        body.CopyTo(frame.AsSpan(HeaderOffset + headerBytes.Length));
        return frame;
    }

    /// <summary>Builds an encrypted frame carrying a small <see cref="UpstreamPayload"/>.</summary>
    private static byte[] BuildEncryptedFrame(string command, long seqId)
    {
        var body = new UpstreamPayload
        {
            Command = command,
            SeqId = seqId,
            RetryCount = 1,
            SubBiz = "mainApp",
        };

        var header = new PacketHeader
        {
            AppId = 13,
            Uid = 311509,
            InstanceId = 42,
            SeqId = seqId,
            Kpn = "ACFUN_APP",
            EncryptionMode = PacketHeader.Types.EncryptionMode.KEncryptionSessionKey,
            DecodedPayloadLen = (uint)body.CalculateSize(),
        };

        return ClientUtils.EncodeFrame(header, body, Key);
    }
}
