using AcFunDanmu.Enums;
using AcFunDanmu.Im.Basic;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using System.Runtime.CompilerServices;
using System.Text;
using static AcFunDanmu.ClientUtils;

namespace AcFunDanmu
{
    public partial class Client
    {
        private const string APP_NAME = "link-sdk";
        private const string SDK_VERSION = "1.4.0.145";
        private const string KPN = "ACFUN_APP.LIVE_MATE";
        private const string KPF = "WINDOWS_PC";
        private const string SUB_BIZ = "mainApp";
        private const string CLIENT_LIVE_SDK_VERSION = "kwai-acfun-live-link";
        private const string LINK_VERSION = "2.13.8";
        private const uint RETRY_COUNT = 1;

        private int _appId;
        private ulong _heartbeatSeqId;
        private long _instanceId;

        private long _seqId = 1;
        private byte[]? _sessionKey;
        private int _ticketIndex;

        private string Ticket => _tickets is { Length: > 0 } tickets
            ? tickets[Math.Min(_ticketIndex, tickets.Length - 1)]
            : string.Empty;
        private void Register(int appId, RegisterResponse register)
        {
            _appId = appId;
            _instanceId = register.InstanceId;
            _sessionKey = register.SessKey.ToByteArray();
        }
        private void NextTicket()
        {
            if (_tickets is not { Length: > 0 }) return;
            _ticketIndex = (_ticketIndex + 1) % _tickets.Length;
        }
        private byte[] HandshakeRequest()
        {
            var handshake = new HandshakeRequest
            {
                Unknown1 = 1,
                Unknown2 = 1
            };

            var payload = GeneratePayload(Command.HANDSHAKE, handshake);

            var header = GenerateHeader(payload.CalculateSize(),
                PacketHeader.Types.EncryptionMode.KEncryptionServiceToken);
            header.TokenInfo = new TokenInfo
            {
                TokenType = TokenInfo.Types.TokenType.KServiceToken,
                Token = ByteString.CopyFrom(_serviceToken, Encoding.UTF8)
            };
#if DEBUG
            Logger.LogTrace("--------");
            Logger.LogTrace("Up\t\t {HeaderSeqId}, {SeqId}, {Command}", header.SeqId, payload.SeqId,
                payload.Command);
            Logger.LogTrace("Header: {Header}", header);
            Logger.LogTrace("Payload Base64: {Payload}", payload.ToByteString().ToBase64());
            Logger.LogTrace("Payload: {Payload}", payload);
            Logger.LogTrace("\t{Handshake}", handshake);
            Logger.LogTrace("--------");
#endif
            return EncodeFrame(header, payload, _securityKey);
        }
        private byte[] RegisterRequest()
        {
            var register = new RegisterRequest
            {
                AppInfo = new AppInfo
                {
                    SdkVersion = CLIENT_LIVE_SDK_VERSION,
                    LinkVersion = LINK_VERSION
                },
                DeviceInfo = new DeviceInfo
                {
                    PlatformType = DeviceInfo.Types.PlatformType.H5Windows,
                    DeviceModel = "h5"
                },
                PresenceStatus = Im.Basic.RegisterRequest.Types.PresenceStatus.KPresenceOnline,
                AppActiveStatus = Im.Basic.RegisterRequest.Types.ActiveStatus.KAppInForeground,
                InstanceId = _instanceId,
                ZtCommonInfo = new ZtCommonInfo
                {
                    Kpn = KPN,
                    Kpf = KPF,
                    Uid = _userId
                }
            };

            var payload = GeneratePayload(Command.REGISTER, register);

            var header = GenerateHeader(payload.CalculateSize(),
                PacketHeader.Types.EncryptionMode.KEncryptionServiceToken);
            header.TokenInfo = new TokenInfo
            {
                TokenType = TokenInfo.Types.TokenType.KServiceToken,
                // The service token is an opaque string, not base64. It must be sent exactly as the handshake
                // sends it (UTF-8 bytes); decoding it threw FormatException on the real token and aborted the
                // session one step after a successful handshake. The Go implementation (orzogc/acfundanmu)
                // does `[]byte(t.ServiceToken)` for both messages.
                Token = ByteString.CopyFrom(_serviceToken, Encoding.UTF8)
            };

            Interlocked.Increment(ref _seqId);
#if DEBUG
            Logger.LogTrace("--------");
            Logger.LogTrace("Up\t\t {HeaderSeqId}, {SeqId}, {Command}", header.SeqId, payload.SeqId,
                payload.Command);
            Logger.LogTrace("Header: {Header}", header);
            Logger.LogTrace("Payload Base64: {Payload}", payload.ToByteString().ToBase64());
            Logger.LogTrace("Payload: {Payload}", payload);
            Logger.LogTrace("\t{Register}", register);
            Logger.LogTrace("--------");
#endif
            return EncodeFrame(header, payload, _securityKey);
        }
        private byte[] KeepAliveRequest()
        {
            var keepAlive = new KeepAliveRequest
            {
                PresenceStatus = Im.Basic.RegisterRequest.Types.PresenceStatus.KPresenceOnline,
                AppActiveStatus = Im.Basic.RegisterRequest.Types.ActiveStatus.KAppInForeground
            };

            var payload = GeneratePayload(Command.KEEP_ALIVE, keepAlive);

            var header = GenerateHeader(payload.CalculateSize());

            Interlocked.Increment(ref _seqId);
#if DEBUG
            Logger.LogTrace("--------");
            Logger.LogTrace("Up\t\t {HeaderSeqId}, {SeqId}, {Command}", header.SeqId, payload.SeqId,
                payload.Command);
            Logger.LogTrace("Header: {Header}", header);
            Logger.LogTrace("Payload Base64: {Payload}", payload.ToByteString().ToBase64());
            Logger.LogTrace("Payload: {Payload}", payload);
            Logger.LogTrace("\t{KeepAlive}", keepAlive);
            Logger.LogTrace("--------");
#endif
            return EncodeFrame(header, payload, _sessionKey);
        }
        private byte[] EnterRoomRequest()
        {
            var enterRoom = new ZtLiveCsEnterRoom
            {
                EnterRoomAttach = _enterRoomAttach,
                ClientLiveSdkVersion = CLIENT_LIVE_SDK_VERSION
            };

            var cmd = GenerateCommand(GlobalCommand.ENTER_ROOM, enterRoom);

            var payload = GeneratePayload(Command.GLOBAL_COMMAND, cmd);

            var header = GenerateHeader(payload.CalculateSize());

            Interlocked.Increment(ref _seqId);
#if DEBUG
            Logger.LogTrace("--------");
            Logger.LogTrace("Up\t\t {HeaderSeqId}, {SeqId}, {Command}", header.SeqId, payload.SeqId,
                payload.Command);
            Logger.LogTrace("Header: {Header}", header);
            Logger.LogTrace("Payload Base64: {Payload}", payload.ToByteString().ToBase64());
            Logger.LogTrace("Payload: {Payload}", payload);
            Logger.LogTrace("\t{Command}", cmd);
            Logger.LogTrace("\t\t{EnterRoom}", enterRoom);
            Logger.LogTrace("--------");
#endif
            return EncodeFrame(header, payload, _sessionKey);
        }
        private byte[] PushMessageResponse(long headerSeqId)
        {
            var payload = GeneratePayload(Command.PUSH_MESSAGE);

            var header = GenerateHeader(payload.CalculateSize());
            header.SeqId = headerSeqId;
#if DEBUG
            Logger.LogTrace("--------");
            Logger.LogTrace("Up\t\t {HeaderSeqId}, {SeqId}, {Command}", header.SeqId, payload.SeqId,
                payload.Command);
            Logger.LogTrace("Header: {Header}", header);
            Logger.LogTrace("Payload Base64: {Payload}", payload.ToByteString().ToBase64());
            Logger.LogTrace("Payload: {Payload}", payload);
            Logger.LogTrace("\t{PushMessage}", "Empty");
            Logger.LogTrace("--------");
#endif
            return EncodeFrame(header, payload, _sessionKey);
        }
        private byte[] HeartbeatRequest()
        {
            var heartbeat = new ZtLiveCsHeartbeat
            {
				ClientTimestampMs = (ulong)DateTimeOffset.Now.ToUnixTimeMilliseconds(),
                Sequence = _heartbeatSeqId
            };

            var cmd = GenerateCommand(GlobalCommand.HEARTBEAT, heartbeat);

            var payload = GeneratePayload(Command.GLOBAL_COMMAND, cmd);

            var header = GenerateHeader(payload.CalculateSize());

            _heartbeatSeqId++;
            Interlocked.Increment(ref _seqId);
#if DEBUG
            Logger.LogTrace("--------");
            Logger.LogTrace("Up\t\t {HeaderSeqId}, {SeqId}, {Command}", header.SeqId, payload.SeqId,
                payload.Command);
            Logger.LogTrace("Header: {Header}", header);
            Logger.LogTrace("Payload Base64: {Payload}", payload.ToByteString().ToBase64());
            Logger.LogTrace("Payload: {Payload}", payload);
            Logger.LogTrace("\t{Command}", cmd);
            Logger.LogTrace("\t\t{Heartbeat}", heartbeat);
            Logger.LogTrace("--------");
#endif
            return EncodeFrame(header, payload, _sessionKey);
        }
        private byte[] UserExitRequest()
        {
            var userExit = GenerateCommand(GlobalCommand.USER_EXIT);

            var payload = GeneratePayload(Command.GLOBAL_COMMAND, userExit);

            var header = GenerateHeader(payload.CalculateSize());

            Interlocked.Increment(ref _seqId);
#if DEBUG
            Logger.LogTrace("--------");
            Logger.LogTrace("Up\t\t {HeaderSeqId}, {SeqId}, {Command}", header.SeqId, payload.SeqId,
                payload.Command);
            Logger.LogTrace("Header: {Header}", header);
            Logger.LogTrace("Payload Base64: {Payload}", payload.ToByteString().ToBase64());
            Logger.LogTrace("Payload: {Payload}", payload);
            Logger.LogTrace("\t{UserExit}", userExit);
            Logger.LogTrace("--------");
#endif
            return EncodeFrame(header, payload, _sessionKey);
        }
        private byte[] UnRegisterRequest()
        {
            var payload = GeneratePayload(Command.UNREGISTER);

            var header = GenerateHeader(payload.CalculateSize());
#if DEBUG
            Logger.LogTrace("--------");
            Logger.LogTrace("Up\t\t {HeaderSeqId}, {SeqId}, {Command}", header.SeqId, payload.SeqId,
                payload.Command);
            Logger.LogTrace("Header: {Header}", header);
            Logger.LogTrace("Payload Base64: {Payload}", payload.ToByteString().ToBase64());
            Logger.LogTrace("Payload: {Payload}", payload);
            Logger.LogTrace("\t{UnRegister}", "Empty");
            Logger.LogTrace("--------");
#endif
            return EncodeFrame(header, payload, _sessionKey);
        }
        private byte[] PingRequest()
        {
            var ping = new PingRequest
            {
                PingType = Im.Basic.PingRequest.Types.PingType.KPostRegister
            };

            var payload = GeneratePayload(Command.PING, ping);

            var header = GenerateHeader(payload.CalculateSize());
#if DEBUG
            Logger.LogTrace("--------");
            Logger.LogTrace("Up\t\t {HeaderSeqId}, {SeqId}, {Command}", header.SeqId, payload.SeqId,
                payload.Command);
            Logger.LogTrace("Header: {Header}", header);
            Logger.LogTrace("Payload Base64: {Payload}", payload.ToByteString().ToBase64());
            Logger.LogTrace("Payload: {Payload}", payload);
            Logger.LogTrace("\t{Ping}", ping);
            Logger.LogTrace("--------");
#endif
            return EncodeFrame(header, payload, _sessionKey);
        }
        private ZtLiveCsCmd GenerateCommand(string command, IMessage? msg = null) =>
            new()
            {
                CmdType = command,
                Ticket = Ticket,
                LiveId = LiveId,
                Payload = msg?.ToByteString() ?? ByteString.Empty
            };
        private UpstreamPayload GeneratePayload(string command, IMessage? msg = null) =>
            new()
            {
                Command = command,
                RetryCount = RETRY_COUNT,
                SeqId = _seqId,
                SubBiz = SUB_BIZ,
                PayloadData = msg?.ToByteString() ?? ByteString.Empty
            };
        private PacketHeader GenerateHeader(int bodyLength,
            in PacketHeader.Types.EncryptionMode encryptionMode =
                PacketHeader.Types.EncryptionMode.KEncryptionSessionKey) =>
            new()
            {
                AppId = _appId,
                Uid = _userId,
                InstanceId = _instanceId,
                DecodedPayloadLen = Convert.ToUInt32(bodyLength),
                EncryptionMode = encryptionMode,
                SeqId = _seqId,
                Kpn = KPN
            };
    }
}
