using AcFunDanmu.Models.Client;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Text.Json;

namespace AcFunDanmu;

/// <summary>The state of a QR login attempt.</summary>
public enum QrCodeState
{
    /// <summary>No phone has scanned the code yet.</summary>
    Waiting,

    /// <summary>The code is scanned and the phone is showing a confirmation prompt.</summary>
    Scanned,

    /// <summary>The code expired, or the scan was cancelled on the phone.</summary>
    Expired,

    /// <summary>The phone confirmed the login and the response cookies sit in the cookie container.</summary>
    Accepted,
}

/// <summary>One QR code, as handed to the caller for display.</summary>
public sealed class QrCodeChallenge(string token, string signature, string pngBase64, DateTimeOffset expiresAt)
{
    public string Token { get; } = token;

    /// <summary>Rotated by the server as the login progresses; every later request needs the newest value.</summary>
    public string Signature { get; internal set; } = signature;

    /// <summary>The QR code as a base64-encoded PNG, ready to write to a file or decode for display.</summary>
    public string PngBase64 { get; } = pngBase64;

    public DateTimeOffset ExpiresAt { get; } = expiresAt;

    public byte[] ToPngBytes() => Convert.FromBase64String(PngBase64);
}

/// <summary>
/// Signs in by having an AcFun phone app scan a QR code.
/// </summary>
/// <remarks>
/// <para>
/// Three GET requests to <c>scan.acfun.cn</c>: <c>start</c> returns the code image and a token, <c>scanResult</c>
/// polls until the phone scans it, and <c>acceptResult</c> returns the session cookies once the phone confirms.
/// Both poll endpoints block for a while server-side, so a request may take much longer than the poll interval.
/// </para>
/// <para>
/// The successful response carries cookies, not a token. The caller exchanges them for an app token through
/// <c>id.app.acfun.cn/rest/app/token/get</c>, which authenticates by cookie alone.
/// </para>
/// </remarks>
public sealed class QrCodeLogin
{
    private const string StartUrl = "https://scan.acfun.cn/rest/pc-direct/qr/start?type=WEB_LOGIN&_=";
    private const string ScanUrl = "https://scan.acfun.cn/rest/pc-direct/qr/scanResult?qrLoginToken=";
    private const string AcceptUrl = "https://scan.acfun.cn/rest/pc-direct/qr/acceptResult?qrLoginToken=";
    private const string Referer = "https://live.acfun.cn/";

    /// <summary>Result codes the server returns for a code that can no longer be used.</summary>
    private const int TokenExpired = 100400002;
    private const int TokenCancelled = 100400004;

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    private readonly HttpClient _client;
    private readonly ILogger _logger;

    public QrCodeLogin(CookieContainer cookies, ILogger? logger = null)
    {
        _logger = logger ?? NullLogger.Instance;

        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            UseCookies = true,
            CookieContainer = cookies,
        };

        _client = new HttpClient(handler);
        _client.DefaultRequestHeaders.Referrer = new Uri(Referer);
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
    }

    /// <summary>Requests a new code. The image is a base64 PNG.</summary>
    public async Task<QrCodeChallenge> StartAsync(CancellationToken cancellationToken = default)
    {
        var json = await GetStringAsync($"{StartUrl}{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
            cancellationToken);

        var response = JsonSerializer.Deserialize(json, ClientModelsContext.Default.QrCodeStart);
        if (response == null || response.Result != 0 || string.IsNullOrEmpty(response.QrLoginToken) ||
            string.IsNullOrEmpty(response.QrLoginSignature) || string.IsNullOrEmpty(response.ImageData))
        {
            throw new InvalidOperationException(
                $"AcFun did not return a QR code: {response?.ErrorMsg ?? json}");
        }

        var expiresAt = DateTimeOffset.Now.AddMilliseconds(response.ExpireTime);
        _logger.LogInformation("QR code expires at {ExpiresAt:HH:mm:ss}", expiresAt);

        return new QrCodeChallenge(response.QrLoginToken, response.QrLoginSignature, response.ImageData, expiresAt);
    }

    /// <summary>Polls the scan state once.</summary>
    public async Task<QrCodeState> PollScanAsync(QrCodeChallenge challenge,
        CancellationToken cancellationToken = default)
    {
        var status = await QueryAsync(ScanUrl, challenge, cancellationToken);

        if (status.Result == 0)
        {
            // A successful poll rotates the signature, so keep the newest one.
            if (!string.IsNullOrEmpty(status.QrLoginSignature)) challenge.Signature = status.QrLoginSignature!;
            if (status.Status == "SCANNED") return QrCodeState.Scanned;
            return QrCodeState.Waiting;
        }

        return Classify(status.Result);
    }

    /// <summary>Polls the accept state once. Returns true once the phone confirms the login.</summary>
    public async Task<bool> PollAcceptAsync(QrCodeChallenge challenge,
        CancellationToken cancellationToken = default)
    {
        var status = await QueryAsync(AcceptUrl, challenge, cancellationToken);

        return status.Result == 0 && status.Status == "ACCEPTED";
    }

    /// <summary>
    /// Waits for the phone to scan and confirm. Returns true when the phone confirms, false when the code
    /// expires or the phone cancels the scan.
    /// </summary>
    public async Task<bool> WaitForAcceptAsync(QrCodeChallenge challenge,
        CancellationToken cancellationToken = default)
    {
        var scanned = false;

        while (DateTimeOffset.Now < challenge.ExpiresAt)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!scanned)
            {
                var state = await PollScanAsync(challenge, cancellationToken);
                if (state == QrCodeState.Expired) return false;

                if (state == QrCodeState.Scanned)
                {
                    scanned = true;
                    _logger.LogInformation("QR code scanned, waiting for confirmation");
                }
            }
            else if (await PollAcceptAsync(challenge, cancellationToken))
            {
                _logger.LogInformation("QR code confirmed");
                return true;
            }

            await Task.Delay(PollInterval, cancellationToken);
        }

        _logger.LogInformation("QR code expired");
        return false;
    }

    /// <summary>Maps a non-zero result code to a state.</summary>
    internal static QrCodeState Classify(int result) => result switch
    {
        TokenExpired or TokenCancelled => QrCodeState.Expired,
        _ => QrCodeState.Waiting,
    };

    private async Task<QrCodeStatus> QueryAsync(string endpoint, QrCodeChallenge challenge,
        CancellationToken cancellationToken)
    {
        var url = $"{endpoint}{Uri.EscapeDataString(challenge.Token)}&qrLoginSignature=" +
                  $"{Uri.EscapeDataString(challenge.Signature)}&_={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";

        var json = await GetStringAsync(url, cancellationToken);

        return JsonSerializer.Deserialize(json, ClientModelsContext.Default.QrCodeStatus)
               ?? new QrCodeStatus { Result = -1, ErrorMsg = json };
    }

    /// <summary>GETs a string; the .NET Standard target has no cancellable overload.</summary>
    private Task<string> GetStringAsync(string url, CancellationToken cancellationToken)
    {
#if NET5_0_OR_GREATER
        return _client.GetStringAsync(url, cancellationToken);
#else
        return GetStringCompatAsync(url, cancellationToken);
#endif
    }

#if !NET5_0_OR_GREATER
    private async Task<string> GetStringCompatAsync(string url, CancellationToken cancellationToken)
    {
        using var response = await _client.GetAsync(url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
    }
#endif
}
