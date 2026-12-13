using System.Text.Json.Serialization;

namespace AcFunDanmu.Models.Client
{
    /// <summary>Response of <c>scan.acfun.cn/rest/pc-direct/qr/start</c>.</summary>
    public sealed class QrCodeStart
    {
        [JsonPropertyName("result")] public int Result { get; set; }

        [JsonPropertyName("qrLoginToken")] public string? QrLoginToken { get; set; }

        [JsonPropertyName("qrLoginSignature")] public string? QrLoginSignature { get; set; }

        /// <summary>Base64-encoded PNG of the QR code.</summary>
        [JsonPropertyName("imageData")] public string? ImageData { get; set; }

        /// <summary>Milliseconds until the code expires, relative to the request time.</summary>
        [JsonPropertyName("expireTime")] public long ExpireTime { get; set; }

        [JsonPropertyName("error_msg")] public string? ErrorMsg { get; set; }
    }

    /// <summary>Response of <c>scanResult</c> and <c>acceptResult</c>.</summary>
    public sealed class QrCodeStatus
    {
        [JsonPropertyName("result")] public int Result { get; set; }

        /// <summary><c>SCANNED</c> while the phone shows the confirmation prompt, <c>ACCEPTED</c> once confirmed.</summary>
        [JsonPropertyName("status")] public string? Status { get; set; }

        /// <summary>Rotated on every successful scan poll, and required by the next request.</summary>
        [JsonPropertyName("qrLoginSignature")] public string? QrLoginSignature { get; set; }

        [JsonPropertyName("error_msg")] public string? ErrorMsg { get; set; }
    }
}
