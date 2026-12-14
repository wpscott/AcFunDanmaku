using AcFunDanmu.Enums;
using AcFunDanmu.Im.Basic;
using AcFunDanmu.Im.Cloud.Config;
using AcFunDanmu.Im.Cloud.Message;
using AcFunDanmu.Im.Message;
using Google.Protobuf;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AcFunDanmu;

/// <summary>One private-message envelope, as it arrived.</summary>
/// <param name="ContentType">The declared type, or null when the server sent a value the enum does not cover.</param>
/// <param name="RawContentType">The integer as sent, so unknown values survive round-trips.</param>
/// <param name="Content">The type-tagged body. Parse it with the type that matches <paramref name="ContentType"/>.</param>
public sealed record ImMessage(
    long SeqId,
    long TargetId,
    long FromUid,
    long ToUid,
    long TimestampMs,
    ImcMessageType? ContentType,
    int RawContentType,
    string Title,
    ByteString Content)
{
    /// <summary>A copy that keeps the type, sequence and time but drops the participants and the body.</summary>
    /// <remarks>This lets a log or a telemetry pipeline record that a message arrived without recording it.</remarks>
    public ImMessage Redacted() => this with
    {
        TargetId = 0,
        FromUid = 0,
        ToUid = 0,
        Title = string.Empty,
        Content = ByteString.Empty,
    };
}

/// <summary>A push this client does not model. Surfaced rather than dropped, so nothing is silently lost.</summary>
public sealed record ImUnknownPush(string Command, int ContentType, ByteString Payload);

/// <summary>What the private-message socket is doing.</summary>
public enum ImConnectionState
{
    Connecting,

    /// <summary>The server accepted the register; the account is signed in.</summary>
    Registered,

    /// <summary>The conversation list arrived, so monitoring is live.</summary>
    Ready,

    /// <summary>The socket dropped and the client is dialling again.</summary>
    Reconnecting,

    /// <summary>The server rejected the token, so the client must run a QR login again.</summary>
    LoginRequired,

    /// <summary>The server says this command or service is unavailable to the account.</summary>
    Disabled,

    Failed,

    Stopped,
}

/// <summary>A state change worth showing to the caller.</summary>
public sealed record ImStatus(ImConnectionState State, string? Detail = null, int ErrorCode = 0);

/// <summary>
/// The private-message link socket: a second, independent connection alongside the live danmu client.
/// </summary>
/// <remarks>
/// <para>
/// The IM service speaks the same framing and encryption as the live service, so only the identity and the
/// command set differ: <c>kpn</c> is <c>ACFUN_APP</c> rather than <c>ACFUN_APP.LIVE_MATE</c>, and it requires a
/// signed-in account because private messages belong to a user.
/// </para>
    /// <para>
    /// Unknown content types are first-class: the server sends values that are not in <see cref="ImcMessageType"/>,
    /// so a filter that trusts the enum would drop traffic.
    /// </para>
/// </remarks>
public sealed class ImClient : IAsyncDisposable
{
    /// <summary>How many sessions to backfill on connect. The real client pulls on load too.</summary>
    private const int SessionsToBackfill = 5;

    /// <summary>Messages requested per session when backfilling.</summary>
    private const int BackfillCount = 20;

    private LinkConnection? _connection;
    private readonly Func<IDanmuTransport> _transportFactory;
    private readonly CancellationTokenSource _lifetime = new();
    private bool _fatal;
    private bool _backfilled;
    private bool _disposed;
    private readonly ILogger<ImClient> _logger;
    private readonly LinkIdentity _identity;

    private SyncCookie? _syncCookie;
    private bool _sessionListRetried;

    public ImClient(LinkIdentity identity, ILogger<ImClient>? logger = null)
        : this(identity, logger, null)
    {
    }

    /// <summary>Seam for tests: lets a host supply the transport instead of dialling klink.</summary>
    internal ImClient(LinkIdentity identity, ILogger<ImClient>? logger, Func<IDanmuTransport>? transportFactory)
    {
        identity = identity ?? throw new ArgumentNullException(nameof(identity));

        _logger = logger ?? NullLogger<ImClient>.Instance;
        _identity = identity;
        _transportFactory = transportFactory ?? (() => new WebSocketTransport(identity.Cookies));
    }

    /// <summary>Raised for every message, whether it arrived as a push or was pulled.</summary>
    public event Action<ImClient, ImMessage>? MessageReceived;

    /// <summary>Raised for a push whose command this client does not model.</summary>
    public event Action<ImClient, ImUnknownPush>? PushUnhandled;

    /// <summary>Raised for each connection-state change: register accepted, monitoring live, token rejected, stopped.</summary>
    public event Action<ImClient, ImStatus>? StatusChanged;

    /// <summary>Raised once per session list, so a caller can resolve the accounts it names.</summary>
    public event Action<ImClient, IReadOnlyList<ChatSession>>? SessionsReceived;

    private void RaiseStatus(ImConnectionState state, string? detail = null, int errorCode = 0)
    {
        _logger.LogInformation("Private-message socket {State}{Detail}", state,
            string.IsNullOrEmpty(detail) ? string.Empty : $": {detail}");

        try
        {
            StatusChanged?.Invoke(this, new ImStatus(state, detail, errorCode));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "StatusChanged handler threw");
        }
    }

    private static ImConnectionState Classify(int errorCode) => (LinkErrorCode)errorCode switch
    {
        LinkErrorCode.InvalidToken or LinkErrorCode.InvalidTokenPasswordChanged or
        LinkErrorCode.InvalidTokenTokenExpired or LinkErrorCode.InvalidTokenTokenValueError or
        LinkErrorCode.InvalidTokenLoginOnOtherDevice or LinkErrorCode.InvalidFormatToken =>
            ImConnectionState.LoginRequired,

        LinkErrorCode.ServiceUnavailable or LinkErrorCode.InvalidCommand => ImConnectionState.Disabled,

        _ => ImConnectionState.Failed,
    };

    /// <summary>Raised when a message carries a <c>contentType</c> outside <see cref="ImcMessageType"/>.</summary>
    public event Action<ImClient, ImMessage>? UnknownContentType;

    public long UserId => _identity.UserId;

    /// <summary>
    /// Whether to request history for the first few conversations once the session list arrives.
    /// </summary>
    /// <remarks>Off by default; history pulls add traffic per conversation, so a caller opts in.</remarks>
    public bool BackfillOnConnect { get; init; }

    /// <summary>Conversation ids to pull as soon as the socket registers, regardless of the session list.</summary>
    public long[] PullOnConnect { get; init; } = [];

    /// <summary>Whether to dial again after the socket drops.</summary>
    public bool Reconnect { get; init; } = true;

    /// <summary>Delay before the first reconnect attempt; each later attempt doubles it.</summary>
    public TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How many times to dial again before giving up.</summary>
    public int MaxReconnectAttempts { get; init; } = 5;

    /// <summary>
    /// Connects, registers, and dispatches until the socket closes or <paramref name="cancellationToken"/> fires.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var token = linked.Token;

        for (var attempt = 0; ; attempt++)
        {
            var connection = new LinkConnection(_transportFactory(), _identity, _logger);
            _connection = connection;
            _fatal = false;

            var outcome = await RunSessionAsync(connection, token).ConfigureAwait(false);

            _connection = null;
            await connection.DisposeAsync().ConfigureAwait(false);

            if (outcome == SessionOutcome.Fatal || _fatal || token.IsCancellationRequested) return;
            if (!Reconnect) return;

            if (attempt >= MaxReconnectAttempts)
            {
                RaiseStatus(ImConnectionState.Failed, "reconnect attempts exhausted");
                return;
            }

            var delay = TimeSpan.FromMilliseconds(ReconnectDelay.TotalMilliseconds * Math.Pow(2, attempt));
            RaiseStatus(ImConnectionState.Reconnecting, $"attempt {attempt + 1} after {delay.TotalSeconds:0.#}s");

            try
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task<SessionOutcome> RunSessionAsync(LinkConnection connection, CancellationToken cancellationToken)
    {
        RaiseStatus(ImConnectionState.Connecting);

        try
        {
            await connection.OpenAsync().ConfigureAwait(false);

            // The link services register directly; this protocol has no handshake command.
            if (connection.RequiresHandshake)
                throw new NotSupportedException("The private-message socket has no handshake command.");

            await connection.SendAsync(connection.RegisterRequest()).ConfigureAwait(false);

            var buffer = new byte[ClientUtils.FrameHeaderLength + 256 * 1024];

            while (connection.IsOpen && !cancellationToken.IsCancellationRequested)
            {
                var read = await connection.ReceiveAsync(buffer).ConfigureAwait(false);

                if (read == 0)
                {
                    _logger.LogInformation("Private-message socket closed by the server");
                    break;
                }

                var downstream = ClientUtils.Decode(DownstreamPayload.Parser, buffer.AsSpan(0, read),
                    connection.SecurityKey, connection.SessionKey, out _);

                if (downstream == null)
                {
                    _logger.LogError("Dropped an undecodable IM frame ({Length} bytes)", read);
                    continue;
                }

                try
                {
                    await DispatchAsync(downstream).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Dispatching {Command}", downstream.Command);
                }
            }

            RaiseStatus(ImConnectionState.Stopped);
            return SessionOutcome.Disconnected;
        }
        catch (OperationCanceledException)
        {
            RaiseStatus(ImConnectionState.Stopped);
            return SessionOutcome.Fatal;
        }
        catch (Exception ex)
        {
            RaiseStatus(ImConnectionState.Failed, ex.Message);
            return SessionOutcome.Disconnected;
        }
    }

    private enum SessionOutcome
    {
        Disconnected,
        Fatal,
    }

    /// <summary>Requests the service configuration. Harmless and cheap; the real client does it on connect.</summary>
    public Task SendClientConfigGetAsync() =>
        Connection.SendAsync(Connection.Encode(Command.CLIENT_CONFIG_GET,
            new ClientConfigGetRequest { Version = 1 })).AsTask();

    /// <summary>Requests the conversation list.</summary>
    public Task SendSessionListAsync(SyncCookie? syncCookie = null, int categoryId = 0) =>
        Connection.SendAsync(Connection.Encode(Command.MESSAGE_SESSION,
            new SessionListRequest { SyncCookie = syncCookie, CategoryId = categoryId })).AsTask();
    /// <summary>Requests history for one conversation.</summary>
    /// <param name="targetId">The conversation's user id, from <see cref="SessionListResponse"/>.</param>
    /// <param name="maxSeq">Sequence to read back from; 0 asks the server for the newest window.</param>
    public Task SendPullOldAsync(long targetId, long maxSeq = 0, int count = BackfillCount)
    {
        _logger.LogDebug("Pulling conversation {TargetId} from seq {MaxSeq}, count {Count}", targetId, maxSeq,
            count);

        return Connection.SendAsync(Connection.Encode(Command.MESSAGE_PULL_OLD, new PullOldRequest
        {
            Target = new User { AppId = 0, Uid = targetId },
            TargetId = targetId,
            StrTargetId = targetId.ToString(CultureInfo.InvariantCulture),
            MaxSeq = maxSeq,
            Count = count,
        })).AsTask();
    }

    public void Stop() => _connection?.Cancel();

    private LinkConnection Connection =>
        _connection ?? throw new InvalidOperationException("The private-message socket is not running.");

    private async Task DispatchAsync(DownstreamPayload downstream)
    {
        switch (downstream.Command)
        {
            case Command.REGISTER:
                if (downstream.ErrorCode != 0)
                {
                    var state = Classify(downstream.ErrorCode);
                    RaiseStatus(state, downstream.ErrorMsg, downstream.ErrorCode);
                    _fatal = state is ImConnectionState.LoginRequired or ImConnectionState.Disabled;
                    break;
                }

                var register = RegisterResponse.Parser.ParseFrom(downstream.PayloadData);
                Connection.ApplyRegister(register);
                RaiseStatus(ImConnectionState.Registered, $"uid {UserId}");

                await SendClientConfigGetAsync().ConfigureAwait(false);
                await SendSessionListAsync().ConfigureAwait(false);

                break;

            case Command.CLIENT_CONFIG_GET:
                var config = ClientConfigGetResponse.Parser.ParseFrom(downstream.PayloadData);
                _logger.LogDebug("Client config version {Version}", config.Version);
                break;

            case Command.MESSAGE_SESSION:
                var sessions = SessionListResponse.Parser.ParseFrom(downstream.PayloadData);
                if (sessions.SyncCookie != null) _syncCookie = sessions.SyncCookie;
                HandleSessionList(sessions);
                RaiseStatus(ImConnectionState.Ready, $"{sessions.Sessions.Count} conversation(s)");

                // The captured client always sends a cookie. Without one the server can answer empty, so
                // retry once with an explicit empty cookie before concluding the mailbox has nothing.
                if (sessions.Sessions.Count == 0 && !_sessionListRetried)
                {
                    _sessionListRetried = true;
                    _logger.LogInformation("Session list came back empty, retrying with an explicit sync cookie");
                    await SendSessionListAsync(_syncCookie ?? new SyncCookie()).ConfigureAwait(false);
                }

                await ApplyPullsAsync(sessions).ConfigureAwait(false);
                break;

            case Command.MESSAGE_PULL_OLD:
                var pulled = PullOldResponse.Parser.ParseFrom(downstream.PayloadData);
                _logger.LogDebug("Pull returned {Count} message(s)", pulled.Messages.Count);
                foreach (var message in pulled.Messages) Raise(message);
                break;

            case ImEnums.PUSH_MESSAGE:
                Raise(Im.Message.Message.Parser.ParseFrom(downstream.PayloadData));
                break;

            case ImEnums.PUSH_SESSION:
            case ImEnums.PUSH_SYNC_SESSION:
            case ImEnums.DATA_UPDATE:
            case ImEnums.PUSH_PASS_THROUGH:
            case ImEnums.PUSH_CHANNEL_MESSAGE:
            case ImEnums.PUSH_GROUP_MESSAGE:
            case ImEnums.PUSH_CHANNEL_BASIC_INFO:
                // Typing indicators, session deltas and data updates: not modelled yet, but never swallowed.
                PushUnhandled?.Invoke(this, new ImUnknownPush(downstream.Command, 0, downstream.PayloadData));
                break;

            default:
                _logger.LogDebug("Unhandled IM command {Command} (error {ErrorCode})", downstream.Command,
                    downstream.ErrorCode);

                if (downstream.ErrorCode != 0)
                {
                    var state = Classify(downstream.ErrorCode);
                    if (state != ImConnectionState.Failed)
                        RaiseStatus(state, downstream.ErrorMsg, downstream.ErrorCode);
                }
                PushUnhandled?.Invoke(this, new ImUnknownPush(downstream.Command ?? "(empty)", 0,
                    downstream.PayloadData));
                break;
        }
    }

    private void HandleSessionList(SessionListResponse response)
    {
        _logger.LogInformation(
            "Private-message session list: {Count} conversation(s), category {CategoryId}, full fetch {FullFetch}, cookie {HasCookie}",
            response.Sessions.Count, response.CategoryId, !response.NotFullFetch, response.SyncCookie != null);

        foreach (var session in response.Sessions)
        {
            _logger.LogInformation(
                "Conversation {TargetId} ({TargetType}, category {Category}): {Unread} unread, max seq {MaxSeq}",
                session.Target?.Uid ?? 0, session.ChatTargetType, session.CategoryId, session.UnreadMsgCount,
                session.MaxSeqId);
        }

        try
        {
            SessionsReceived?.Invoke(this, response.Sessions);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SessionsReceived handler threw");
        }
    }

    /// <summary>Issues the pulls a session list calls for: explicit targets first, then history once.</summary>
    private async Task ApplyPullsAsync(SessionListResponse response)
    {
        foreach (var target in PullOnConnect)
        {
            var known = response.Sessions.FirstOrDefault(session => (session.Target?.Uid ?? 0) == target);
            await PullSafelyAsync(target, known?.MaxSeqId ?? 0).ConfigureAwait(false);
        }

        if (!BackfillOnConnect || _backfilled) return;

        _backfilled = true;

        foreach (var session in response.Sessions.Take(SessionsToBackfill))
        {
            var targetId = session.Target?.Uid ?? 0;
            if (targetId == 0) continue;

            await PullSafelyAsync(targetId, session.MaxSeqId).ConfigureAwait(false);
        }
    }

    private async Task PullSafelyAsync(long targetId, long maxSeq)
    {
        try
        {
            await SendPullOldAsync(targetId, maxSeq).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not backfill conversation {UserId}", targetId);
        }
    }

    private void Raise(Im.Message.Message message)
    {
        var rawType = message.ContentType;
        var known = Enum.IsDefined(typeof(ImcMessageType), rawType);
        var contentType = known ? (ImcMessageType)rawType : (ImcMessageType?)null;

        // Placeholders are structural, not content; counting them as messages would inflate every total.
        if (contentType == ImcMessageType.PlaceHolder) return;

        var envelope = new ImMessage(message.SeqId, message.TargetId, message.FromUser?.Uid ?? 0,
            message.ToUser?.Uid ?? 0, message.TimestampMs, contentType, rawType, message.Title,
            message.Content);
        MessageReceived?.Invoke(this, envelope);

        if (!known)
        {
            _logger.LogInformation("Message with unknown contentType {ContentType} from {TargetId}", rawType,
                message.TargetId);
            UnknownContentType?.Invoke(this, envelope);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;

        _disposed = true;
        _lifetime.Cancel();

        if (_connection is not null) await _connection.DisposeAsync().ConfigureAwait(false);

        _lifetime.Dispose();
    }
}
