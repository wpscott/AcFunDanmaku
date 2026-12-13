using AcFunDanmu.Enums;
using AcFunDanmu.Im.Basic;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;

namespace AcFunDanmu;

/// <summary>Everything a link connection needs to authenticate and identify itself.</summary>
/// <param name="AppId">13 for AcFun's clients.</param>
/// <param name="Kpn">Product name, e.g. <c>ACFUN_APP</c> for private messages, <c>ACFUN_APP.LIVE_MATE</c> for danmu.</param>
/// <param name="ServiceToken">Opaque token from the login call; sent verbatim, never base64-decoded.</param>
/// <param name="SecurityKey">The <em>decoded</em> bytes of <c>ssecurity</c>/<c>acSecurity</c>.</param>
public sealed record LinkIdentity(
    int AppId,
    long UserId,
    string Kpn,
    string Kpf,
    string SubBiz,
    string ServiceToken,
    byte[] SecurityKey,
    CookieContainer Cookies,
    string? DeviceId = null)
{
    public static LinkIdentity ForPrivateMessages(long userId, string serviceToken, byte[] securityKey,
        CookieContainer cookies, string? deviceId = null) =>
        new(0, userId, "ACFUN_APP", "PC_WEB", string.Empty, serviceToken, securityKey, cookies, deviceId);
}

/// <summary>
/// One authenticated link connection: transport, sequence numbers, keys and frame encoding.
/// </summary>
/// <remarks>
/// The live danmu client and the private-message client differ only in <see cref="LinkIdentity"/> and in which
/// commands they send, so the session mechanics live here. One instance owns exactly one socket, one sequence
/// counter and one cancellation source.
/// </remarks>
internal sealed class LinkConnection : IAsyncDisposable
{
    private readonly IDanmuTransport _transport;
    private readonly LinkIdentity _identity;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _cancellation = new();

    private long _seqId = 1;
    private long _instanceId;
    private int _appId;
    private byte[]? _sessionKey;
    private bool _disposed;

    public LinkConnection(IDanmuTransport transport, LinkIdentity identity, ILogger? logger = null)
    {
        _transport = transport;
        _identity = identity;
        _logger = logger ?? NullLogger.Instance;
        _appId = identity.AppId;
    }

    public long UserId => _identity.UserId;

    /// <summary>The service-token key, needed to decode the register response.</summary>
    public byte[] SecurityKey => _identity.SecurityKey;

    public byte[]? SessionKey => _sessionKey;

    public bool RequiresHandshake => _transport.RequiresHandshake;

    public bool IsOpen => _transport.IsOpen && !_cancellation.IsCancellationRequested;

    public CancellationToken Token => _cancellation.Token;

    public Task OpenAsync() => _transport.OpenAsync(_cancellation.Token);

    public ValueTask SendAsync(byte[] frame) => _transport.SendAsync(frame, _cancellation.Token);

    public ValueTask<int> ReceiveAsync(Memory<byte> buffer) => _transport.ReceiveAsync(buffer, _cancellation.Token);

    /// <summary>Applies what <c>Basic.Register</c> told us: the session key, instance id and app id.</summary>
    public void ApplyRegister(RegisterResponse register)
    {
        _sessionKey = register.SessKey.Length > 0 ? register.SessKey.ToByteArray() : _sessionKey;
        _instanceId = register.InstanceId;
    }

    /// <summary>Frames a command using the service token, for the register exchange.</summary>
    public byte[] EncodeWithServiceToken(string command, IMessage? message) =>
        Encode(command, message, serviceToken: true);

    /// <summary>Frames a command using the session key, which is what everything after register uses.</summary>
    public byte[] Encode(string command, IMessage? message) => Encode(command, message, serviceToken: false);

    private byte[] Encode(string command, IMessage? message, bool serviceToken)
    {
        var key = serviceToken ? _identity.SecurityKey : _sessionKey;
        if (key == null)
            throw new InvalidOperationException($"No {(serviceToken ? "service" : "session")} key is available yet.");

        var seqId = Interlocked.Increment(ref _seqId);

        var payload = new UpstreamPayload
        {
            Command = command,
            SeqId = seqId,
            RetryCount = 1,
            SubBiz = _identity.SubBiz,
            PayloadData = message?.ToByteString() ?? ByteString.Empty,
        };

        var header = new PacketHeader
        {
            AppId = _appId,
            Uid = _identity.UserId,
            InstanceId = _instanceId,
            DecodedPayloadLen = (uint)payload.CalculateSize(),
            EncryptionMode = serviceToken
                ? PacketHeader.Types.EncryptionMode.KEncryptionServiceToken
                : PacketHeader.Types.EncryptionMode.KEncryptionSessionKey,
            SeqId = seqId,
            Kpn = _identity.Kpn,
        };

        if (serviceToken)
            header.TokenInfo = new TokenInfo
            {
                TokenType = TokenInfo.Types.TokenType.KServiceToken,
                Token = ByteString.CopyFrom(_identity.ServiceToken, System.Text.Encoding.UTF8),
            };

        _logger.LogTrace("Up {Command} seq {SeqId}", command, seqId);

        return ClientUtils.EncodeFrame(header, payload, key);
    }

    /// <summary>The <c>Basic.Register</c> request, framed and ready to send.</summary>
    public byte[] RegisterRequest() => EncodeWithServiceToken(Command.REGISTER, new Im.Basic.RegisterRequest
    {
        AppInfo = new AppInfo { SdkVersion = "2.13.11-rc.2", LinkVersion = "2.13.8" },
        DeviceInfo = new DeviceInfo
        {
            PlatformType = DeviceInfo.Types.PlatformType.H5Windows,
            DeviceModel = "h5",
            DeviceId = _identity.DeviceId ?? string.Empty,
        },
        PresenceStatus = Im.Basic.RegisterRequest.Types.PresenceStatus.KPresenceOnline,
        AppActiveStatus = Im.Basic.RegisterRequest.Types.ActiveStatus.KAppInForeground,
        ZtCommonInfo = new ZtCommonInfo
        {
            Kpn = _identity.Kpn,
            Kpf = _identity.Kpf,
            Uid = _identity.UserId,
            Did = _identity.DeviceId ?? string.Empty,
        },
    });

    public void Cancel() => _cancellation.Cancel();

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        _cancellation.Cancel();
        await _transport.DisposeAsync().ConfigureAwait(false);
        _cancellation.Dispose();
    }
}
