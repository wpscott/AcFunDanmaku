using AcFunDanmu;
using AcFunDanmu.Models.Client;
using System.Text.Json;
using Xunit;

namespace AcFunDanmu.Tests;

/// <summary>
/// Covers the parts of QR login that do not need a phone: state classification and response parsing.
/// </summary>
/// <remarks>
/// The result codes are the interesting case. A poll while the code is unread returns a non-zero result, so a
/// caller that treats "non-zero" as failure aborts a login that is still perfectly alive; only these two codes
/// mean the code is dead.
/// </remarks>
public sealed class QrCodeLoginTests
{
    [Theory]
    [InlineData(100400002)] // token expired
    [InlineData(100400004)] // token canceled
    public void DeadCodesMapToExpired(int result)
    {
        Assert.Equal(QrCodeState.Expired, QrCodeLogin.Classify(result));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(100400001)]
    [InlineData(-1)]
    public void OtherNonZeroCodesKeepPolling(int result)
    {
        Assert.Equal(QrCodeState.Waiting, QrCodeLogin.Classify(result));
    }

    [Fact]
    public void StartResponseParsesEveryFieldTheFlowNeeds()
    {
        const string json = """
            {"result":0,"qrLoginToken":"tok","qrLoginSignature":"sig",
             "imageData":"iVBORw0KGgo=","expireTime":180000}
            """;

        var response = JsonSerializer.Deserialize(json, ClientModelsContext.Default.QrCodeStart);

        Assert.NotNull(response);
        Assert.Equal(0, response.Result);
        Assert.Equal("tok", response.QrLoginToken);
        Assert.Equal("sig", response.QrLoginSignature);
        Assert.Equal(180000, response.ExpireTime);
        Assert.NotEmpty(response.ImageData ?? string.Empty);
    }

    [Fact]
    public void ScanResponseCarriesTheRotatedSignature()
    {
        const string json = """
            {"result":0,"status":"SCANNED","qrLoginSignature":"rotated"}
            """;

        var response = JsonSerializer.Deserialize(json, ClientModelsContext.Default.QrCodeStatus);

        Assert.NotNull(response);
        Assert.Equal("SCANNED", response.Status);
        Assert.Equal("rotated", response.QrLoginSignature);
    }

    [Fact]
    public void ChallengeDecodesThePng()
    {
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        var challenge = new QrCodeChallenge("tok", "sig", Convert.ToBase64String(png), DateTimeOffset.Now);

        Assert.Equal(png, challenge.ToPngBytes());
    }

    [Fact]
    public void ChallengeSignatureIsReplaceable()
    {
        var challenge = new QrCodeChallenge("tok", "original", "AAAA", DateTimeOffset.Now) { Signature = "rotated" };

        Assert.Equal("rotated", challenge.Signature);
    }
}
