using AcFunDanmu;
using AcFunDanmu.Enums;
using AcFunDanmu.Im.Basic;
using AcFunDanmu.Im.Cloud.Message;
using Google.Protobuf;
using System.Net;
using Xunit;

namespace AcFunDanmu.Tests;

/// <summary>
/// Drives <see cref="ImClient"/> with fabricated frames over an in-memory transport: no network, no credentials.
/// </summary>
/// <remarks>
/// The scenarios mirror the wire sequence: a register exchange on the service-token key, then session-key traffic
/// carrying content types from <see cref="ImcMessageType"/> plus at least one value outside it. The client must
/// surface the unknown one instead of dropping it.
/// </remarks>
public sealed class ImClientTests
{
    private static readonly byte[] SecurityKey =
    [
        0x00, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77,
        0x88, 0x99, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF,
    ];

    private static readonly byte[] SessionKey =
    [
        0x75, 0xAE, 0x3D, 0xFD, 0x55, 0x37, 0x64, 0xBF,
        0xEF, 0xB1, 0x7A, 0xF9, 0xF2, 0x59, 0x94, 0x9C,
    ];

    [Fact]
    public async Task RegisterIsSentFirstAndSessionKeyIsAdopted()
    {
        var transport = new FakeTransport();
        transport.Enqueue(BuildRegisterResponse(transport));
        await using var client = NewClient(transport);

        await client.RunAsync(TestContext.Current.CancellationToken);

        // First frame out is Basic.Register, and it must be service-token encrypted.
        var first = ClientUtils.Decode(DownstreamPayload.Parser, transport.Sent[0], SecurityKey, SecurityKey,
            out var header);
        Assert.NotNull(first);
        Assert.Equal(Command.REGISTER, first.Command);
        Assert.NotNull(header.TokenInfo);
        Assert.Equal("ACFUN_APP", header.Kpn);
        // The captured web client registers with appId 0, and the server keys the session list on the identity.
        Assert.Equal(0, header.AppId);

        // After register the client asks for config and the session list.
        Assert.True(transport.Sent.Count >= 3, $"expected config and session requests, sent {transport.Sent.Count}");
    }

    [Fact]
    public async Task MessagesAreRaisedWithTheirContentType()
    {
        var transport = new FakeTransport();
        transport.Enqueue(BuildRegisterResponse(transport));
        transport.Enqueue(BuildPush(transport, 11, (int)ImcMessageType.Text, "hello"));
        transport.Enqueue(BuildPush(transport, 12, (int)ImcMessageType.Custom, "payload"));

        await using var client = NewClient(transport);
        var received = new List<ImMessage>();
        client.MessageReceived += (_, message) => received.Add(message);

        await client.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, received.Count);
        Assert.Equal(ImcMessageType.Text, received[0].ContentType);
        Assert.Equal(11, received[0].TargetId);
        Assert.Equal(ImcMessageType.Custom, received[1].ContentType);
    }

    [Fact]
    public async Task UnknownContentTypeIsSurfacedNotDropped()
    {
        // 10001 is outside ImcMessageType.
        var transport = new FakeTransport();
        transport.Enqueue(BuildRegisterResponse(transport));
        transport.Enqueue(BuildPush(transport, 21, 10001, "unclassified"));

        await using var client = NewClient(transport);
        var unknown = new List<ImMessage>();
        client.UnknownContentType += (_, message) => unknown.Add(message);

        await client.RunAsync(TestContext.Current.CancellationToken);

        var message = Assert.Single(unknown);
        Assert.Null(message.ContentType);
        Assert.Equal(10001, message.RawContentType);
    }

    [Fact]
    public async Task PlaceHolderMessagesAreNotContent()
    {
        var transport = new FakeTransport();
        transport.Enqueue(BuildRegisterResponse(transport));
        transport.Enqueue(BuildPush(transport, 31, (int)ImcMessageType.PlaceHolder, string.Empty));
        transport.Enqueue(BuildPush(transport, 32, (int)ImcMessageType.Text, "real"));

        await using var client = NewClient(transport);
        var received = new List<ImMessage>();
        client.MessageReceived += (_, message) => received.Add(message);

        await client.RunAsync(TestContext.Current.CancellationToken);

        var message = Assert.Single(received);
        Assert.Equal(32, message.TargetId);
    }

    [Fact]
    public async Task UnmodelledPushesAreReported()
    {
        var transport = new FakeTransport();
        transport.Enqueue(BuildRegisterResponse(transport));
        transport.Enqueue(BuildFrame(ImEnums.DATA_UPDATE, ByteString.Empty, serviceToken: false));

        await using var client = NewClient(transport);
        var unhandled = new List<ImUnknownPush>();
        client.PushUnhandled += (_, push) => unhandled.Add(push);

        await client.RunAsync(TestContext.Current.CancellationToken);

        var push = Assert.Single(unhandled);
        Assert.Equal(ImEnums.DATA_UPDATE, push.Command);
    }

    [Fact]
    public async Task BackfillCarriesTheTargetUserTheServerRequires()
    {
        var transport = new FakeTransport();
        transport.Enqueue(BuildRegisterResponse(transport));
        transport.Enqueue(BuildSessionList(transport, targetUid: 42, maxSeq: 7));

        await using var client = NewClient(transport, backfill: true);
        await client.RunAsync(TestContext.Current.CancellationToken);

        var pull = transport.Sent
            .Select(frame => ClientUtils.Decode(UpstreamPayload.Parser, frame, SecurityKey, SessionKey, out _))
            .FirstOrDefault(message => message?.Command == Command.MESSAGE_PULL_OLD);

        Assert.NotNull(pull);

        var request = AcFunDanmu.Im.Message.PullOldRequest.Parser.ParseFrom(pull!.PayloadData);

        // Sending only targetId makes the server answer with zero messages.
        Assert.Equal(42, request.Target?.Uid);
        Assert.Equal(42, request.TargetId);
        Assert.Equal("42", request.StrTargetId);
        Assert.Equal(7, request.MaxSeq);
        Assert.True(request.Count > 0);
    }

    private static byte[] BuildSessionList(FakeTransport transport, long targetUid, long maxSeq)
    {
        var response = new AcFunDanmu.Im.Message.SessionListResponse
        {
            SyncCookie = new SyncCookie { SyncOffset = 1 },
        };

        response.Sessions.Add(new AcFunDanmu.Im.Message.ChatSession
        {
            Target = new User { AppId = 0, Uid = targetUid },
            MaxSeqId = maxSeq,
        });

        var downstream = new DownstreamPayload
        {
            Command = Command.MESSAGE_SESSION,
            SeqId = 1,
            PayloadData = response.ToByteString(),
        };

        var header = new PacketHeader
        {
            AppId = 0,
            Uid = 311509,
            InstanceId = 42,
            DecodedPayloadLen = (uint)downstream.CalculateSize(),
            EncryptionMode = PacketHeader.Types.EncryptionMode.KEncryptionSessionKey,
            SeqId = 1,
            Kpn = "ACFUN_APP",
        };

        return ClientUtils.EncodeFrame(header, downstream, SessionKey);
    }
    [Fact]
    public async Task EachPulledMessageIsRaisedOnce()
    {
        var transport = new FakeTransport();
        transport.Enqueue(BuildRegisterResponse(transport));
        transport.Enqueue(BuildSessionList(transport, targetUid: 42, maxSeq: 7));
        transport.Enqueue(BuildPullResponse(transport, messages: 2));

        await using var client = NewClient(transport);
        var received = new List<ImMessage>();
        client.MessageReceived += (_, message) => received.Add(message);

        await client.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, received.Count);
        Assert.Equal([1L, 2L], received.Select(m => m.SeqId).OrderBy(seq => seq).ToArray());
    }

    private static byte[] BuildPullResponse(FakeTransport transport, int messages)
    {
        var response = new AcFunDanmu.Im.Message.PullOldResponse();

        for (var i = 1; i <= messages; i++)
        {
            response.Messages.Add(new AcFunDanmu.Im.Message.Message
            {
                SeqId = i,
                TargetId = 0,
                FromUser = new User { AppId = 0, Uid = 42 },
                ToUser = new User { AppId = 0, Uid = 311509 },
                TimestampMs = 1797000000000 + i,
                ContentType = (int)ImcMessageType.Text,
                Content = ByteString.CopyFromUtf8("hello"),
            });
        }

        var downstream = new DownstreamPayload
        {
            Command = Command.MESSAGE_PULL_OLD,
            SeqId = 2,
            PayloadData = response.ToByteString(),
        };

        var header = new PacketHeader
        {
            AppId = 0,
            Uid = 311509,
            InstanceId = 42,
            DecodedPayloadLen = (uint)downstream.CalculateSize(),
            EncryptionMode = PacketHeader.Types.EncryptionMode.KEncryptionSessionKey,
            SeqId = 2,
            Kpn = "ACFUN_APP",
        };

        return ClientUtils.EncodeFrame(header, downstream, SessionKey);
    }
    [Fact]
    public async Task ReportsTheConnectionLifecycle()
    {
        var transport = new FakeTransport();
        transport.Enqueue(BuildRegisterResponse(transport));
        transport.Enqueue(BuildSessionList(transport, targetUid: 42, maxSeq: 7));
        transport.Enqueue(BuildPullResponse(transport, messages: 1));

        await using var client = NewClient(transport);
        var states = new List<ImConnectionState>();
        client.StatusChanged += (_, status) => states.Add(status.State);

        await client.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(
            [ImConnectionState.Connecting, ImConnectionState.Registered, ImConnectionState.Ready,
                ImConnectionState.Stopped],
            states);
    }

    [Fact]
    public async Task ReportsARejectedTokenInsteadOfSigningIn()
    {
        var transport = new FakeTransport();
        transport.Enqueue(BuildError(Command.REGISTER, (int)LinkErrorCode.InvalidToken));

        await using var client = NewClient(transport);
        var statuses = new List<ImStatus>();
        client.StatusChanged += (_, status) => statuses.Add(status);

        await client.RunAsync(TestContext.Current.CancellationToken);

        var rejected = Assert.Single(statuses, status => status.State == ImConnectionState.LoginRequired);
        Assert.Equal((int)LinkErrorCode.InvalidToken, rejected.ErrorCode);
        Assert.DoesNotContain(statuses, status => status.State == ImConnectionState.Registered);
    }

    private static byte[] BuildError(string command, int errorCode)
    {
        var downstream = new DownstreamPayload
        {
            Command = command,
            SeqId = 1,
            ErrorCode = errorCode,
            ErrorMsg = "test",
        };

        var header = new PacketHeader
        {
            AppId = 0,
            Uid = 311509,
            InstanceId = 42,
            DecodedPayloadLen = (uint)downstream.CalculateSize(),
            EncryptionMode = PacketHeader.Types.EncryptionMode.KEncryptionServiceToken,
            SeqId = 1,
            Kpn = "ACFUN_APP",
        };

        return ClientUtils.EncodeFrame(header, downstream, SecurityKey);
    }
    [Fact]
    public async Task BackfillsOnceAcrossReconnects()
    {
        var transports = new List<FakeTransport>();

        await using var client = NewClient(() =>
        {
            var transport = new FakeTransport();
            transport.Enqueue(BuildRegisterResponse(transport));
            transport.Enqueue(BuildSessionList(transport, targetUid: 42, maxSeq: 7));
            transports.Add(transport);
            return transport;
        }, reconnect: true, maxReconnectAttempts: 1, backfill: true);

        await client.RunAsync(TestContext.Current.CancellationToken);

        var pulls = transports
            .SelectMany(transport => transport.Sent)
            .Select(frame => ClientUtils.Decode(UpstreamPayload.Parser, frame, SecurityKey, SessionKey, out _))
            .Count(upstream => upstream?.Command == Command.MESSAGE_PULL_OLD);

        Assert.Equal(2, transports.Count);
        Assert.Equal(1, pulls);
    }
    [Fact]
    public async Task DialsAgainAfterTheSocketDrops()
    {
        var transports = new List<FakeTransport>();

        await using var client = NewClient(() =>
        {
            var transport = new FakeTransport();
            transport.Enqueue(BuildRegisterResponse(transport));
            transports.Add(transport);
            return transport;
        }, reconnect: true, maxReconnectAttempts: 1);

        var states = new List<ImConnectionState>();
        client.StatusChanged += (_, status) => states.Add(status.State);

        await client.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(2, transports.Count);
        Assert.Contains(ImConnectionState.Reconnecting, states);
        Assert.Equal(2, states.Count(state => state == ImConnectionState.Connecting));
    }
    [Fact]
    public async Task DoesNotRedialWhenTheServerRejectsTheToken()
    {
        var connections = 0;

        await using var client = NewClient(() =>
        {
            var transport = new FakeTransport();
            transport.Enqueue(BuildError(Command.REGISTER, (int)LinkErrorCode.InvalidToken));
            connections++;
            return transport;
        }, reconnect: true, maxReconnectAttempts: 3);

        await client.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, connections);
    }
    private static ImClient NewClient(FakeTransport transport, bool backfill = false) =>
        NewClient(() => transport, backfill: backfill);

    private static ImClient NewClient(Func<IDanmuTransport> factory, bool reconnect = false,
        int maxReconnectAttempts = 1, bool backfill = false) =>
        new(LinkIdentity.ForPrivateMessages(311509, "opaque-service-token", SecurityKey, new CookieContainer()),
            null, factory)
        {
            Reconnect = reconnect,
            ReconnectDelay = TimeSpan.FromMilliseconds(1),
            MaxReconnectAttempts = maxReconnectAttempts,
            BackfillOnConnect = backfill,
        };

    /// <summary>Basic.Register carrying the session key the rest of the session is encrypted with.</summary>
    private static byte[] BuildRegisterResponse(FakeTransport transport)
    {
        var response = new RegisterResponse
        {
            InstanceId = 1334952662474288,
            SessKey = ByteString.CopyFrom(SessionKey),
        };

        transport.SessionKeyKnown = true;
        return BuildFrame(Command.REGISTER, response.ToByteString(), serviceToken: true, response);
    }

    private static byte[] BuildPush(FakeTransport transport, long targetId, int contentType, string title)
    {
        var message = new Im.Message.Message
        {
            SeqId = targetId * 10,
            TargetId = targetId,
            TimestampMs = 1797027086843,
            ContentType = contentType,
            Title = title,
            Content = ByteString.CopyFromUtf8(title),
        };

        return BuildFrame(ImEnums.PUSH_MESSAGE, message.ToByteString(), serviceToken: false);
    }

    private static byte[] BuildFrame(string command, ByteString payloadData, bool serviceToken,
        IMessage? _ = null)
    {
        var downstream = new DownstreamPayload
        {
            Command = command,
            SeqId = 1,
            PayloadData = payloadData,
        };

        var header = new PacketHeader
        {
            AppId = 13,
            Uid = 311509,
            InstanceId = 42,
            DecodedPayloadLen = (uint)downstream.CalculateSize(),
            EncryptionMode = serviceToken
                ? PacketHeader.Types.EncryptionMode.KEncryptionServiceToken
                : PacketHeader.Types.EncryptionMode.KEncryptionSessionKey,
            SeqId = 1,
            Kpn = "ACFUN_APP",
        };

        return ClientUtils.EncodeFrame(header, downstream, serviceToken ? SecurityKey : SessionKey);
    }

    /// <summary>In-memory transport: hands out queued frames, records what the client wrote.</summary>
    private sealed class FakeTransport : IDanmuTransport
    {
        private readonly Queue<byte[]> _inbound = new();

        public List<byte[]> Sent { get; } = [];

        public bool SessionKeyKnown { get; set; }

        public bool RequiresHandshake => false;

        public bool IsOpen => true;

        public void Enqueue(byte[] frame) => _inbound.Enqueue(frame);

        public Task OpenAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public ValueTask SendAsync(ReadOnlyMemory<byte> frame, CancellationToken cancellationToken)
        {
            Sent.Add(frame.ToArray());
            return ValueTask.CompletedTask;
        }

        public ValueTask<int> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken)
        {
            if (_inbound.Count == 0) return ValueTask.FromResult(0);

            var frame = _inbound.Dequeue();
            frame.CopyTo(destination);
            return ValueTask.FromResult(frame.Length);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
