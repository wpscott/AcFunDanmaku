using AcFunDanmu.Enums;
using AcFunDanmu.Im.Basic;
using AcFunDanmu.Models.Client;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Net;
using static AcFunDanmu.ClientUtils;
using HeartbeatTimer = System.Timers.Timer;

namespace AcFunDanmu
{
    public delegate void SignalHandler(Client sender, string messageType, ByteString payload);

    public delegate void Initialize();

    public delegate void Start();

    public delegate void End();

    /// <summary>
    /// A push signal whose container has already been parsed.
    /// </summary>
    /// <param name="MessageType">The wire message type, e.g. <c>ZtLiveScActionSignal</c>.</param>
    /// <param name="Container">
    /// The parsed <c>ZtLiveScActionSignal</c>, <c>ZtLiveScStateSignal</c> or <c>ZtLiveScNotifySignal</c>, or null
    /// for a type this client does not parse.
    /// </param>
    public sealed record LiveSignal(string MessageType, IMessage? Container);

    public partial class Client : IAsyncDisposable
    {
        [Obsolete("Use StartAsync(long, CancellationToken). This overload cannot report failures.")]
        public void Start(string hostId)
        {
            if (string.IsNullOrEmpty(hostId) || !long.TryParse(hostId, out var id))
            {
                Logger.LogCritical("Invalid Host id: {HostId}", hostId);
                return;
            }

            Start(id);
        }

        [Obsolete("Use StartAsync(long, CancellationToken). This overload cannot report failures.")]
        public void Start(long hostId) => _ = StartAsync(hostId);

        /// <summary>Releases the socket and the receive loop.</summary>
        public async ValueTask DisposeAsync() => await DisposeTransportAsync();

        private async Task HandleCommandAsync(PacketHeader header, DownstreamPayload stream,
            HeartbeatTimer heartbeatTimer)
        {
            // Guarded: the params array and boxed longs behind these calls are allocated per invocation regardless
            // of level, and this runs once per received frame.
            if (Logger.IsEnabled(LogLevel.Trace))
            {
                Logger.LogTrace("--------");
                Logger.LogTrace("Down\t\t {HeaderSeqId}, {SeqId}, {Command}", header.SeqId, stream.SeqId,
                    stream.Command);
                Logger.LogTrace("Header: {Header}", header);
                Logger.LogTrace("Payload: {Payload}", stream);
            }
            switch (stream.Command)
            {
                case Command.GLOBAL_COMMAND:
                    HandleGlobalCommand(stream, heartbeatTimer);
                    break;
                case Command.KEEP_ALIVE:
                    HandleKeepAlive(stream);
                    break;
                case Command.PING:
                    HandlePing(stream);
                    break;
                case Command.HANDSHAKE:
                    await HandleHandshakeAsync(stream);
                    break;
                case Command.REGISTER:
                    await HandleRegisterAsync(header.AppId, stream);
                    break;
                case Command.UNREGISTER:
                    await HandleUnRegisterAsync(stream);
                    break;
                case Command.PUSH_MESSAGE:
                    await HandlePushMessageAsync(header, stream, heartbeatTimer);
                    break;
                case ImEnums.PUSH_MESSAGE:
                    break;
                default:
                    if (stream.ErrorCode > 0)
                    {
                        Logger.LogWarning("Error： {ErrorCode} - {ErrorMsg}", stream.ErrorCode, stream.ErrorMsg);

                        // 10018 is NOT_REGISTER, not "logged out". The authentication failures are the
                        // INVALID_TOKEN_* codes; 10028 specifically means "logged in on another device".
                        switch (stream.ErrorCode)
                        {
                            case (int)LinkErrorCode.InvalidTokenLoginOnOtherDevice:
                                Stop("Logged in on another device");
                                break;
                            case (int)LinkErrorCode.InvalidTokenPasswordChanged:
                                Stop("Password changed");
                                break;
                            case (int)LinkErrorCode.InvalidToken
                                or (int)LinkErrorCode.InvalidTokenTokenExpired
                                or (int)LinkErrorCode.InvalidTokenTokenValueError
                                or (int)LinkErrorCode.InvalidFormatToken:
                                Stop("Token rejected");
                                break;
                        }

                        Logger.LogDebug("Error Data: {Data}", stream.ErrorData.ToBase64());
                    }
                    else
                    {
                        Logger.LogInformation("Unhandled DownstreamPayload Command: {Command}",
                            stream.Command ?? "Empty");
                        Logger.LogDebug("Command Data: {Data}", stream.ToByteString().ToBase64());
                    }

                    break;
            }

            if (Logger.IsEnabled(LogLevel.Trace)) Logger.LogTrace("--------");
        }

        private void HandleGlobalCommand(DownstreamPayload payload, HeartbeatTimer heartbeatTimer)
        {
            var cmd = ZtLiveCsCmdAck.Parser.ParseFrom(payload.PayloadData);
            Logger.LogTrace("\t{Command}", cmd);
            if (cmd.ErrorCode != 0)
            {
                Stop(cmd.ErrorMsg);
                return;
            }

            switch (cmd.CmdAckType)
            {
                case GlobalCommand.ENTER_ROOM_ACK:
                    var enterRoom = ZtLiveCsEnterRoomAck.Parser.ParseFrom(cmd.Payload);
                    heartbeatTimer.Interval = enterRoom.HeartbeatIntervalMs > 0
                        ? enterRoom.HeartbeatIntervalMs
                        : TimeSpan.FromSeconds(10).TotalMilliseconds;
                    heartbeatTimer.Start();
                    Logger.LogTrace("\t\t{EnterRoom}", enterRoom);
                    break;
                case GlobalCommand.HEARTBEAT_ACK:
                    var heartbeat = ZtLiveCsHeartbeatAck.Parser.ParseFrom(cmd.Payload);
                    Logger.LogTrace("\t\t{Heartbeat}", heartbeat);
                    break;
                case GlobalCommand.USER_EXIT_ACK:
                    var userExit = ZtLiveCsUserExitAck.Parser.ParseFrom(cmd.Payload);
                    Logger.LogTrace("\t\t{UserExit}", userExit);
                    break;
                default:
                    Logger.LogInformation("Unhandled Global.ZtLiveInteractive.CsCmdAck: {Type}",
                        cmd.CmdAckType ?? "Empty");
                    Logger.LogDebug("CsCmdAck Data: {Data}", payload.PayloadData.ToBase64());
                    break;
            }
        }

        private async Task HandleUnRegisterAsync(DownstreamPayload payload)
        {
            var unRegister = UnregisterResponse.Parser.ParseFrom(payload.PayloadData);
            Logger.LogTrace("\t{UnRegister}", unRegister);

            await DisposeTransportAsync();
        }

        private async Task HandlePushMessageAsync(PacketHeader header, DownstreamPayload stream,
            HeartbeatTimer heartbeatTimer)
        {
            var message = ZtLiveScMessage.Parser.ParseFrom(stream.PayloadData);
            Logger.LogTrace("\t{message}", message);
            var payload = message.CompressionType == ZtLiveScMessage.Types.CompressionType.Gzip
                ? Decompress(message.Payload)
                : message.Payload;

            switch (message.MessageType)
            {
                case PushMessage.ACTION_SIGNAL:
                case PushMessage.STATE_SIGNAL:
                case PushMessage.NOTIFY_SIGNAL:
                    // Handled by user
                    RaiseSignal(message.MessageType, payload);
                    break;
                case PushMessage.STATUS_CHANGED:
                    HandleStatusChanged(payload, heartbeatTimer);
                    break;
                case PushMessage.TICKET_INVALID:
                    await HandleTicketInvalidAsync(payload);
                    break;
                default:
                    Logger.LogInformation("Unhandled Push.ZtLiveInteractive.Message: {Type}",
                        message.MessageType ?? "Empty");
                    Logger.LogDebug("CsCmdAck Data: {Data}", stream.PayloadData.ToBase64());
                    break;
            }

            await SendPushMessageResponseAsync(header);
        }

        /// <summary>
        /// Raises <see cref="Handler"/> without letting a consumer exception tear down the receive loop.
        /// </summary>
        /// <remarks>
        /// The handler runs on the socket read loop, so an exception escaping it would end the connection.
        /// </remarks>
        private void RaiseSignal(string messageType, ByteString payload)
        {
            // Parsing costs an object graph per frame, so only do it when someone is listening on the typed event.
            if (SignalReceived != null)
            {
                try
                {
                    SignalReceived(this, new LiveSignal(messageType, ParseSignalContainer(messageType, payload)));
                }
                catch (Exception ex)
                {
                    Logger.LogError(ex, "SignalReceived handler threw for {MessageType}", messageType);
                }
            }

            try
            {
                Handler?.Invoke(this, messageType, payload);
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Handler threw for signal {MessageType}", messageType);
            }
        }

        /// <summary>Parses a signal container once, so consumers do not each re-parse the raw bytes.</summary>
        private IMessage? ParseSignalContainer(string messageType, ByteString payload)
        {
            try
            {
                return messageType switch
                {
                    PushMessage.ACTION_SIGNAL => ZtLiveScActionSignal.Parser.ParseFrom(payload),
                    PushMessage.STATE_SIGNAL => ZtLiveScStateSignal.Parser.ParseFrom(payload),
                    PushMessage.NOTIFY_SIGNAL => ZtLiveScNotifySignal.Parser.ParseFrom(payload),
                    _ => null,
                };
            }
            catch (InvalidProtocolBufferException ex)
            {
                Logger.LogError(ex, "Malformed {MessageType} payload", messageType);
                return null;
            }
        }

        private void HandleStatusChanged(ByteString payload, HeartbeatTimer heartbeatTimer)
        {
            var statusChanged = ZtLiveScStatusChanged.Parser.ParseFrom(payload);
            Logger.LogTrace("\t\t{StatusChanged}", statusChanged);
            if (statusChanged.Type != ZtLiveScStatusChanged.Types.LiveStatusChangedType.LiveClosed &&
                statusChanged.Type != ZtLiveScStatusChanged.Types.LiveStatusChangedType.LiveBanned) return;
            heartbeatTimer.Stop();
            Stop("Live closed");
        }

        /// <summary>
        /// The identity for opening a private-message socket with the account this client already authenticated.
        /// </summary>
        /// <remarks>
        /// The IM socket needs the same user id, service token and decoded security key the live socket obtained, but
        /// its own <c>kpn</c> and a socket of its own. Returning null before a successful initialisation avoids a
        /// second login round trip and a second chance to get the token handling wrong.
        /// </remarks>
        /// <summary>The container the login writes into, for HTTP helpers that need the same session.</summary>
    public CookieContainer Cookies => CookieContainer;

    public LinkIdentity? CreatePrivateMessageIdentity()
        {
            if (_userId <= 0 || string.IsNullOrEmpty(_serviceToken) || _securityKey == null) return null;

            return LinkIdentity.ForPrivateMessages(_userId, _serviceToken, _securityKey, CookieContainer, ImDeviceId);
        }

        private static HttpClient CreateHttpClient(string referer) => CreateHttpClient(new Uri(referer));

        #region Constants

        private const string ACCEPTED_ENCODING = "gzip, deflate";
        private const string VISITOR_ST = "acfun.api.visitor_st";
        private const string MIDGROUND_ST = "acfun.midground.api_st";
        private const string _ACFUN_HOST = "https://live.acfun.cn";
        private static readonly Uri ACFUN_HOST = new(_ACFUN_HOST);
        private const string ACFUN_LOGIN_URL = "https://www.acfun.cn/login";
        private static readonly Uri ACFUN_LOGIN_URI = new(ACFUN_LOGIN_URL);
        private const string ACFUN_SIGN_IN_URL = "https://id.app.acfun.cn/rest/app/login/signin";
        private static readonly Uri ACFUN_SIGN_IN_URI = new(ACFUN_SIGN_IN_URL);
        private const string ACFUN_SAFETY_ID_URL = "https://sec-cdn.gifshow.com/safetyid";
        private static readonly Uri ACFUN_SAFETY_ID_URI = new(ACFUN_SAFETY_ID_URL);
        private const string LIVE_URL = "https://live.acfun.cn/live";
        private static readonly Uri LIVE_URI = new(LIVE_URL);
        private const string LOGIN_URL = "https://id.app.acfun.cn/rest/app/visitor/login";
        private static readonly Uri LOGIN_URI = new(LOGIN_URL);
        private const string GET_TOKEN_URL = "https://id.app.acfun.cn/rest/app/token/get";
        private static readonly Uri GET_TOKEN_URI = new(GET_TOKEN_URL);

        private const string PLAY_URL =
            "https://api.kuaishouzt.com/rest/zt/live/web/startPlay?subBiz=mainApp&kpn=ACFUN_APP.LIVE_MATE&kpf=WINDOWS_PC&userId={0}&did={1}&{2}={3}";

        private const string GIFT_URL =
            "https://api.kuaishouzt.com/rest/zt/live/app/gift/list?subBiz=mainApp&kpn=ACFUN_APP.LIVE_MATE&kpf=WINDOWS_PC&userId={0}&did={1}&{2}={3}";

        private const string WATCHING_URL =
            "https://api.kuaishouzt.com/rest/zt/live/app/watchingList?subBiz=mainApp&kpn=ACFUN_APP.LIVE_MATE&kpf=WINDOWS_PC&userId={0}&did={1}&{2}={3}";

        private const string USER_AGENT = "kuaishou 1.9.0.200";

        private const string SAFETY_ID_CONTENT =
            "{{\"platform\":5,\"app_version\":\"2.0.32\",\"device_id\":\"null\",\"user_id\":\"{0}\"}}";

        private static readonly Dictionary<string, string> LoginForm = new() { { "sid", "acfun.api.visitor" } };

        private static readonly Dictionary<string, string> GetTokenForm = new() { { "sid", "acfun.midground.api" } };

        #endregion

        #region Properties and Fields

        /// <summary>
        /// The gift catalogue, keyed by gift id.
        /// </summary>
        /// <remarks>
        /// Concurrent because the catalogue is filled from a background fetch while the receive loop reads it.
        /// A plain <see cref="Dictionary{TKey,TValue}"/> here could tear a resize mid-read.
        /// </remarks>
        public static readonly ConcurrentDictionary<long, GiftInfo> Gifts = new();

        private static readonly CookieContainer CookieContainer = new();

    /// <summary>
    /// The device id the private-message socket reports, in the <c>web_</c> form the web client uses.
    /// </summary>
    /// <remarks>The value comes from the machine and user, so it stays the same between runs and the server sees one device.</remarks>
    private static readonly string ImDeviceId = CreateImDeviceId();

    private static string CreateImDeviceId()
    {
        var seed = System.Text.Encoding.UTF8.GetBytes($"{Environment.MachineName}|{Environment.UserName}");
#if NET5_0_OR_GREATER
        var hash = System.Security.Cryptography.SHA256.HashData(seed);
        return "web_" + Convert.ToHexString(hash)[..16];
#else
        using var sha = System.Security.Cryptography.SHA256.Create();
        var hash = sha.ComputeHash(seed);
        return "web_" + BitConverter.ToString(hash).Replace("-", string.Empty)[..16];
#endif
    }
        private static readonly string DeviceId = Guid.NewGuid().ToString("D");
        private static bool _isSignIn;

        private long _userId = -1;
        public long HostId { get; private set; }
        public string Host => $"{HostId}";
        public bool IsRunning { get; private set; }

        #endregion

        #region Constructor

        static Client()
        {
            CookieContainer.Add(new Cookie("_did", DeviceId, "/", ".acfun.cn"));
        }

        #endregion
    }
}
