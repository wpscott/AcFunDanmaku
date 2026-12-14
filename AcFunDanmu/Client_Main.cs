using AcFunDanmu.Im.Basic;
using AcFunDanmu.Models.Client;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Timers;
using static AcFunDanmu.ClientUtils;
using HeartbeatTimer = System.Timers.Timer;

namespace AcFunDanmu
{
    public partial class Client
    {
        /// <summary>How many times a transient HTTP failure is retried before giving up.</summary>
        private const int MaxRetries = 3;

        public event SignalHandler? Handler;

        /// <summary>Raised for every push signal, with the container already parsed.</summary>
        public event Action<Client, LiveSignal>? SignalReceived;

        public event Initialize? OnInitialize;
        public event Start? OnStart;
        public event End? OnEnd;

        /// <summary>
        /// Signs in by having the AcFun phone app scan a QR code, and returns the identity for the
        /// private-message socket.
        /// </summary>
        /// <remarks>
        /// The scan returns session cookies. They land in the shared cookie container and
        /// <c>token/get</c> exchanges them for the app token and security key the link services require. Pass
        /// <paramref name="showQrCode"/> the challenge to display. Returns null when the code expires or the user
        /// cancels the scan on the phone.
        /// </remarks>
        public async Task<LinkIdentity?> LoginWithQrCodeAsync(Action<QrCodeChallenge> showQrCode,
            CancellationToken cancellationToken = default)
        {
            var login = new QrCodeLogin(CookieContainer, Logger);
            var challenge = await login.StartAsync(cancellationToken);
            showQrCode(challenge);

            if (!await login.WaitForAcceptAsync(challenge, cancellationToken))
            {
                Logger.LogInformation("QR login did not complete");
                return null;
            }

            var token = await FetchMidgroundTokenAsync(cancellationToken);
            if (token is null || !ApplyToken(token)) return null;

            if (!LoginStore.Save(CookieContainer, token.UserId))
                Logger.LogWarning("Could not write the login to {Path}; the QR code is needed again next run",
                    LoginStore.DefaultPath);
            LogSignIn("QR code", token.UserId);

            return CreatePrivateMessageIdentity();
        }

        /// <summary>
        /// Signs in with the saved cookies instead of a QR code, refreshing the app token.
        /// </summary>
        /// <remarks>
        /// Rejected cookies yield a visitor token, and a visitor cannot own a mailbox. A rejected or missing login
        /// returns null so the caller can fall back to a QR code.
        /// </remarks>
        public async Task<LinkIdentity?> TryRestoreLoginAsync(CancellationToken cancellationToken = default)
        {
            var stored = LoginStore.Load();
            if (stored is null) return null;

            foreach (var cookie in LoginStore.ToCookies(stored)) CookieContainer.Add(cookie);

            var token = await FetchMidgroundTokenAsync(cancellationToken);
            if (token is null || IsVisitor(token.UserId) || !ApplyToken(token))
            {
                Logger.LogInformation("Saved login is no longer valid, sign in again");
                LoginStore.Clear();
                return null;
            }

            LogSignIn("saved cookies", token.UserId);

            if (!LoginStore.Save(CookieContainer, token.UserId))
                Logger.LogWarning("Could not update the saved login at {Path}", LoginStore.DefaultPath);
            return CreatePrivateMessageIdentity();
        }

        private async Task<MidgroundToken?> FetchMidgroundTokenAsync(CancellationToken cancellationToken)
        {
            using var client = CreateHttpClient(LIVE_URI);
            using var form = new FormUrlEncodedContent(GetTokenForm);
            using var response = await client.PostAsync(GET_TOKEN_URI, form, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                Logger.LogError("Get token error: {Content}",
                    await response.Content.ReadAsStringAsync(cancellationToken));
                return null;
            }

            var token = await JsonSerializer.DeserializeAsync(
                await response.Content.ReadAsStreamAsync(cancellationToken),
                ClientModelsContext.Default.MidgroundToken, cancellationToken);

            if (token == null) Logger.LogError("Unable to deserialize MidgroundToken");
            return token;
        }

        private bool ApplyToken(MidgroundToken token)
        {
            var securityKey = DecodeSecurityKey(token.SecurityKey);
            if (securityKey == null) return false;

            _userId = token.UserId;
            _serviceToken = token.ServiceToken;
            _securityKey = securityKey;
            _isSignIn = true;

            return true;
        }

        /// <summary>Visitor uids are 16 digits starting 1000000; they cannot own a mailbox.</summary>
        private static bool IsVisitor(long userId) => userId >= 1_000_000_000_000_000;

        private void LogSignIn(string method, long userId)
        {
            if (IsVisitor(userId))
                Logger.LogWarning("Signed in by {Method} with a visitor identity (uid {UserId}): the server did not accept the cookies, so the mailbox is empty",
                    method, userId);
            else
                Logger.LogInformation("Signed in by {Method} as {UserId}", method, userId);
        }
        public async Task<bool> InitializeWithLogin(string username, string password, string uid)
        {
            await Login(username, password);
            return await Initialize(uid);
        }

        private async Task<bool> Initialize(string hostId)
        {
            if (long.TryParse(hostId, out var id)) return await Initialize(id);

            Logger.LogError("Invalid user id: {HostId}", hostId);
            return false;
        }

        private async Task<bool> Initialize(long hostId, int attempt = 0)
        {
            try
            {
                OnInitialize?.Invoke();
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "OnInitialize handler threw");
            }

            HostId = hostId;
            Logger.LogInformation("Client initializing");
            try
            {
                using var client = CreateHttpClient(LIVE_URI);
                if (_userId == -1 || string.IsNullOrEmpty(_serviceToken) || _securityKey == null)
                {
                    if (_isSignIn)
                    {
                        using var getContent = new FormUrlEncodedContent(GetTokenForm);
                        using var get = await client.PostAsync(GET_TOKEN_URI, getContent);
                        if (!get.IsSuccessStatusCode)
                        {
                            Logger.LogError("Get token error: {Content}",
                                await get.Content.ReadAsStringAsync());
                            return false;
                        }

                        var token = await JsonSerializer.DeserializeAsync(await get.Content.ReadAsStreamAsync(),
                            ClientModelsContext.Default.MidgroundToken);
                        if (token == null)
                        {
                            Logger.LogError("Unable to deserialize MidgroundToken");
                            return false;
                        }

                        _userId = token.UserId;
                        _serviceToken = token.ServiceToken;
                        var securityKey = DecodeSecurityKey(token.SecurityKey);
                        if (securityKey == null) return false;
                        _securityKey = securityKey;
                    }
                    else
                    {
                        using var loginContent = new FormUrlEncodedContent(LoginForm);
                        using var login = await client.PostAsync(LOGIN_URI, loginContent);
                        if (!login.IsSuccessStatusCode)
                        {
                            Logger.LogError("Get token error: {Content}",
                                await login.Content.ReadAsStringAsync());
                            return false;
                        }

                        var token = await JsonSerializer.DeserializeAsync(await login.Content.ReadAsStreamAsync(),
                            ClientModelsContext.Default.VisitorToken);
                        if (token == null)
                        {
                            Logger.LogError("Unable to deserialize VisitorToken");
                            return false;
                        }

                        _userId = token.UserId;
                        _serviceToken = token.ServiceToken;
                        var securityKey = DecodeSecurityKey(token.SecurityKey);
                        if (securityKey == null) return false;
                        _securityKey = securityKey;
                    }
                }

                using var form = new FormUrlEncodedContent(new Dictionary<string, string>
                    { { "authorId", $"{hostId}" }, { "pullStreamType", "FLV" } });
                using var play = await client.PostAsync(
                    string.Format(PLAY_URL, _userId, DeviceId, _isSignIn ? MIDGROUND_ST : VISITOR_ST,
                        _serviceToken), form);
                if (!play.IsSuccessStatusCode)
                {
                    Logger.LogError("Get play info error: {Content}",
                        await play.Content.ReadAsStringAsync());
                    return false;
                }

                var playData =
                    await JsonSerializer.DeserializeAsync(await play.Content.ReadAsStreamAsync(),
                        ClientModelsContext.Default.Play);
                if (playData == null)
                {
                    Logger.LogError("Unable to deserialize Play");
                    return false;
                }

                if (playData.Result > 1)
                {
                    Logger.LogError("PlayData error message: {Message}", playData.ErrorMsg);
                    return false;
                }

                _tickets = playData.Data?.AvailableTickets ?? [];
                _enterRoomAttach = playData.Data?.EnterRoomAttach ?? string.Empty;
                LiveId = playData.Data?.LiveId ?? string.Empty;

                if (Gifts.IsEmpty) await UpdateGiftListAsync();

                Logger.LogInformation("Client initialized");

                return true;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                Logger.LogError(ex, "Initialize failed (attempt {Attempt})", attempt + 1);
                if (attempt + 1 >= MaxRetries) return false;

                await Task.Delay(TimeSpan.FromSeconds(1 << attempt));
                return await Initialize(hostId, attempt + 1);
            }
        }

        public static async Task<bool> Login(string username, string password, int attempt = 0)
        {
            if (_isSignIn) return _isSignIn;
            Logger.LogInformation("Client signing in");
            try
            {
                using var client = CreateHttpClient(ACFUN_LOGIN_URI);
                using var login = await client.GetAsync(ACFUN_LOGIN_URI);
                if (!login.IsSuccessStatusCode)
                {
                    Logger.LogError("Get login error: {Content}", await login.Content.ReadAsStringAsync());
                    return false;
                }

                using var signinContent = new FormUrlEncodedContent(new Dictionary<string, string?>
                {
                    { "username", username },
                    { "password", password },
                    { "key", null },
                    { "captcha", null }
                });
                using var signin = await client.PostAsync(ACFUN_SIGN_IN_URI, signinContent);
                if (!signin.IsSuccessStatusCode)
                {
                    Logger.LogError("Post sign in error: {Content}",
                        await signin.Content.ReadAsStringAsync());
                    return false;
                }

                var user = await JsonSerializer.DeserializeAsync(await signin.Content.ReadAsStreamAsync(),
                    ClientModelsContext.Default.SignIn);
                if (user == null)
                {
                    Logger.LogError("Unable to deserialize SignIn");
                    return false;
                }

                using var sidContent =
                    new StringContent(string.Format(SAFETY_ID_CONTENT, user.UserId));
                using var sid = await client.PostAsync(ACFUN_SAFETY_ID_URI, sidContent);
                if (!sid.IsSuccessStatusCode)
                {
                    Logger.LogError("Post safety id error: {Content}",
                        await sid.Content.ReadAsStringAsync());
                    return false;
                }

                var safetyId =
                    await JsonSerializer.DeserializeAsync(await sid.Content.ReadAsStreamAsync(),
                        ClientModelsContext.Default.SafetyId);
                if (safetyId == null)
                {
                    Logger.LogError("Unable to deserialize SignIn");
                    return false;
                }

                CookieContainer.Add(new Cookie
                {
                    Domain = ".acfun.cn",
                    Name = "safety_id",
                    Value = safetyId.Id
                });

                _isSignIn = true;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                Logger.LogError(ex, "Login failed (attempt {Attempt})", attempt + 1);
                if (attempt + 1 >= MaxRetries) return false;

                await Task.Delay(TimeSpan.FromSeconds(1 << attempt));
                return await Login(username, password, attempt + 1);
            }

            return _isSignIn;
        }

        /// <summary>Fetches the gift catalogue. Never throws, and gives up after <see cref="MaxRetries"/> attempts.</summary>
        private async Task UpdateGiftListAsync(int attempt = 0)
        {
            if (_securityKey == null) return;

            try
            {
                using var client = CreateHttpClient(LIVE_URI);
                var sign = Sign(GiftAll, _securityKey);

                using var gift = await client.PostAsync($"{KuaishouZt}{GiftAll}?{Query}&__clientSign={sign}",
                    null);
                if (!gift.IsSuccessStatusCode) return;
                var giftList =
                    await JsonSerializer.DeserializeAsync(await gift.Content.ReadAsStreamAsync(),
                        ClientModelsContext.Default.GiftList);

                foreach (var item in giftList?.Data?.GiftList ?? [])
                {
                    // A gift without a usable picture is still a valid gift; skip rather than throw.
                    if (item.WebpPicList is not { Length: > 0 }) continue;
                    if (!Uri.TryCreate(item.WebpPicList[0].Url, UriKind.Absolute, out var picture)) continue;

                    Gifts[item.GiftId] = new GiftInfo
                    {
                        Name = item.GiftName,
                        Value = item.GiftPrice,
                        Pic = picture
                    };
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                Logger.LogError(ex, "Update gift list failed (attempt {Attempt})", attempt + 1);

                if (attempt + 1 >= MaxRetries) return;

                await Task.Delay(TimeSpan.FromSeconds(1 << attempt));
                await UpdateGiftListAsync(attempt + 1);
            }
        }

        public async Task<WatchingUser[]> WatchingList(int attempt = 0)
        {
            if (_userId == -1 || string.IsNullOrEmpty(_serviceToken) || string.IsNullOrEmpty(LiveId))
                return [];

            try
            {
                using var client = CreateHttpClient(LIVE_URL);
                using var watchingContent = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    { "visitorId", $"{_userId}" },
                    { "uperId", LiveId }
                });
                using var watching = await client.PostAsync(
                    string.Format(WATCHING_URL, _userId, DeviceId, _isSignIn ? MIDGROUND_ST : VISITOR_ST,
                        _serviceToken), watchingContent);
                if (!watching.IsSuccessStatusCode) return [];

                var watchingList =
                    await JsonSerializer.DeserializeAsync(await watching.Content.ReadAsStreamAsync(),
                        ClientModelsContext.Default.WatchingList);

                return watchingList?.Data?.List ?? [];
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                Logger.LogError(ex, "Watching list failed (attempt {Attempt})", attempt + 1);
                if (attempt + 1 >= MaxRetries) return [];

                await Task.Delay(TimeSpan.FromSeconds(1 << attempt));
                return await WatchingList(attempt + 1);
            }
        }

        /// <summary>
        /// Connects and runs the danmu loop, returning when the session ends or <paramref name="cancellationToken"/>
        /// fires.
        /// </summary>
        /// <remarks>
        /// Failures surface on the returned task instead of escaping a fire-and-forget method, so a caller can
        /// observe them and await completion.
        /// </remarks>
        public async Task StartAsync(long hostId, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(LiveId) || string.IsNullOrEmpty(_enterRoomAttach) || _tickets == null ||
                _tickets.Length == 0 ||
                HostId != hostId)
            {
                if (!await Initialize(hostId))
                {
                    Logger.LogInformation("Client initialize failed, maybe live is end");
                    return;
                }
            }

            await DisposeTransportAsync();

            _transport = new WebSocketTransport(CookieContainer);
            _loopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var token = _loopCts.Token;

            #region Timers

            using var heartbeatTimer = new HeartbeatTimer();
            heartbeatTimer.Elapsed += Heartbeat;
            heartbeatTimer.AutoReset = true;

            #endregion

            try
            {
                IsRunning = true;

                try
                {
                    OnStart?.Invoke();
                }
                catch (Exception ex)
                {
                    Logger.LogError(ex, "OnStart handler threw");
                }

                await _transport.OpenAsync(token);

                // The link services register directly; only the retired TCP transport opened with a handshake.
                if (_transport.RequiresHandshake) await SendFrameAsync(HandshakeRequest());

                await SendFrameAsync(RegisterRequest());

                #region Main loop

                var buffer = new byte[RECEIVE_BUFFER_SIZE];

                while (!token.IsCancellationRequested && _transport is { IsOpen: true })
                {
                    var read = await _transport.ReceiveAsync(buffer, token);

                    // The peer closed the session. Returning 0 rather than throwing is what lets the caller learn
                    // the stream ended instead of spinning on it.
                    if (read == 0)
                    {
                        Logger.LogInformation("Server closed the connection");
                        break;
                    }

                    var downstream = Decode(DownstreamPayload.Parser, buffer.AsSpan(0, read), _securityKey,
                        _sessionKey, out var header);

                    if (downstream == null)
                    {
                        Logger.LogError("Dropped an undecodable frame ({Length} bytes)", read);
                        continue;
                    }

                    await HandleCommandAsync(header, downstream, heartbeatTimer);
                }

                Logger.LogDebug("Client disconnected");
                heartbeatTimer.Stop();

                #endregion
            }
            catch (OperationCanceledException)
            {
                Logger.LogInformation("Client stopped");
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Start");
            }
            finally
            {
                IsRunning = false;
                await DisposeTransportAsync();

                try
                {
                    OnEnd?.Invoke();
                }
                catch (Exception ex)
                {
                    // An async void caller would otherwise take the whole process down here.
                    Logger.LogError(ex, "OnEnd handler threw");
                }
            }
        }

        public void Stop(string? reason = null)
        {
            Logger.LogInformation("Stopping client, reason: {Reason}", reason);

            // Callers are event handlers and cannot await, so the shutdown runs in the background and reports
            // its own failures.
            _ = StopAsync();
        }

        private async Task StopAsync()
        {
            try
            {
                if (_transport is { IsOpen: true })
                {
                    await SendFrameAsync(UserExitRequest());
                    await SendFrameAsync(UnRegisterRequest());
                }
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Stop");
            }
            finally
            {
                await DisposeTransportAsync();

                IsRunning = false;

                _enterRoomAttach = null;
            }
        }

        private void Heartbeat(object? sender, ElapsedEventArgs e) => _ = HeartbeatAsync(sender);

        private async Task HeartbeatAsync(object? sender)
        {
            if (_transport is not { IsOpen: true })
            {
                (sender as HeartbeatTimer)?.Stop();
                return;
            }

            Logger.LogTrace("HEARTBEAT");
            try
            {
                await SendFrameAsync(HeartbeatRequest());

                if (_heartbeatSeqId % 5 == 4) await SendFrameAsync(KeepAliveRequest());
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "Heartbeat");
                (sender as HeartbeatTimer)?.Stop();
            }
        }

        /// <summary>Frames a message and writes it to the transport, in order.</summary>
        private Task SendFrameAsync(byte[] frame) =>
            (_transport ?? throw new InvalidOperationException("The transport is not open."))
            .SendAsync(frame, _loopCts?.Token ?? CancellationToken.None).AsTask();

        /// <summary>Cancels the receive loop and disposes the transport. Safe to call repeatedly.</summary>
        private async Task DisposeTransportAsync()
        {
            var transport = _transport;
            _transport = null;

            var cts = _loopCts;
            _loopCts = null;

            cts?.Cancel();

            if (transport != null) await transport.DisposeAsync();

            cts?.Dispose();
        }

        private async Task HandleHandshakeAsync(DownstreamPayload payload)
        {
            var handshake = HandshakeResponse.Parser.ParseFrom(payload.PayloadData);
            Logger.LogTrace("\t{HandShake}", handshake);

            await SendFrameAsync(RegisterRequest());
        }
        private static void HandleKeepAlive(DownstreamPayload payload)
        {
            var keepAlive = KeepAliveResponse.Parser.ParseFrom(payload.PayloadData);
            Logger.LogTrace("\t{KeepAlive}", keepAlive);
        }
        private static void HandlePing(DownstreamPayload payload)
        {
            var ping = PingResponse.Parser.ParseFrom(payload.PayloadData);
            Logger.LogTrace("\t{Ping}", ping);
        }
        private async Task HandleRegisterAsync(int appId, DownstreamPayload payload)
        {
            var register = RegisterResponse.Parser.ParseFrom(payload.PayloadData);
            Register(appId, register);
            Logger.LogTrace("\t{Register}", register);

            try
            {
                await SendFrameAsync(KeepAliveRequest());
                await SendFrameAsync(EnterRoomRequest());
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Register response");
            }
        }

        private async Task SendPushMessageResponseAsync(PacketHeader header)
        {
            try
            {
                await SendFrameAsync(PushMessageResponse(header.SeqId));
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Push message response");
            }
        }

        private async Task HandleTicketInvalidAsync(ByteString payload)
        {
            var ticketInvalid = ZtLiveScTicketInvalid.Parser.ParseFrom(payload);
            Logger.LogTrace("\t\t{TicketInvalid}", ticketInvalid);

            NextTicket();
            try
            {
                await SendFrameAsync(EnterRoomRequest());
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "Ticket invalid request");
            }
        }
        private static HttpClient CreateHttpClient(Uri referer)
        {
            var client = new HttpClient(
                new HttpClientHandler
                {
                    AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                    UseCookies = true,
                    CookieContainer = CookieContainer
                });
            client.DefaultRequestHeaders.UserAgent.ParseAdd(USER_AGENT);
            client.DefaultRequestHeaders.AcceptEncoding.ParseAdd(ACCEPTED_ENCODING);
            client.DefaultRequestHeaders.Referrer = referer;
            return client;
        }

        /// <summary>
        /// Decodes the <c>ssecurity</c>/<c>acSecurity</c> token into the AES key the link services expect.
        /// </summary>
        /// <remarks>
        /// The key is the <em>decoded</em> bytes, not the base64 text: only those 16 bytes decrypt the server's
        /// reply, while the 24-byte UTF-8 text of the same string fails silently at the first response.
        /// </remarks>
        private static byte[]? DecodeSecurityKey(string securityKey)
        {
            try
            {
                return Convert.FromBase64String(securityKey);
            }
            catch (FormatException ex)
            {
                Logger.LogError(ex, "Security key is not valid base64");
                return null;
            }
        }

        internal static ILogger<Client> Logger { get; private set; } = new NullLogger<Client>();

        public Client(ILogger<Client>? logger = null)
        {
            if (logger != null)
                Logger = logger;
        }

        public Client(long userId, string serviceToken, byte[]? securityKey, string[]? tickets, string? enterRoomAttach,
            string liveId, ILogger<Client>? logger = null) : this(logger)
        {
            _userId = userId;
            _serviceToken = serviceToken;
            _securityKey = securityKey;
            _tickets = tickets;
            _enterRoomAttach = enterRoomAttach;
            LiveId = liveId;
        }


        public string LiveId { get; private set; } = string.Empty;

        private string _serviceToken = string.Empty;
        private byte[]? _securityKey;
        private string? _enterRoomAttach;
        private string[]? _tickets;

        private IDanmuTransport? _transport;
        private CancellationTokenSource? _loopCts;

        /// <summary>
        /// One receive buffer, allocated per connection. The transport delivers whole messages, so this only has
        /// to fit the largest single frame.
        /// </summary>
        private const int RECEIVE_BUFFER_SIZE = 1024 * 1024;
    }
}
