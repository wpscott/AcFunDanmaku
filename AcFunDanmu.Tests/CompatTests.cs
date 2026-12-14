using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using AcFunDanmu;
using Xunit;

namespace AcFunDanmu.Tests;

/// <summary>
/// Exercises the helpers that the .NET Standard 2.1 target relies on in place of newer framework APIs.
/// </summary>
public class CompatTests
{
    [Fact]
    public void EncryptsAndDecryptsCbc()
    {
        using var aes = Aes.Create();
        aes.Key = Enumerable.Range(0, 32).Select(index => (byte)index).ToArray();
        var iv = Enumerable.Range(32, 16).Select(index => (byte)index).ToArray();
        var plain = System.Text.Encoding.UTF8.GetBytes("the quick brown fox jumps over the lazy dog");

        var cipher = new byte[(plain.Length / 16 + 1) * 16];
        var written = CryptoCompat.EncryptCbcFallback(aes, plain, iv, cipher);

        var expected = aes.EncryptCbc(plain, iv, PaddingMode.PKCS7);
        Assert.Equal(expected, cipher[..written]);

        var round = new byte[plain.Length];
        var decrypted = CryptoCompat.DecryptCbcFallback(aes, cipher[..written], iv, round);
        Assert.Equal(plain, round[..decrypted]);
    }

    [Fact]
    public void EncodesBase64Url()
    {
        var bytes = new byte[] { 0xfb, 0xff, 0x00, 0x3e };

        Assert.Equal("-_8APg", CryptoCompat.ToBase64UrlFallback(bytes));
    }

    [Fact]
    public void InflatesZlib()
    {
        var payload = System.Text.Encoding.UTF8.GetBytes("hello zlib");
        using var compressed = new MemoryStream();

        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            zlib.Write(payload);
        }

        compressed.Position = 0;
        using var inflated = new MemoryStream();
        Zlib.Inflate(compressed, inflated);

        Assert.Equal(payload, inflated.ToArray());
    }

    [Fact]
    public void FindsCookiesByKnownHosts()
    {
        var container = new CookieContainer();
        container.Add(new Cookie("a", "1", "/", "www.acfun.cn"));
        container.Add(new Cookie("b", "2", "/", "api-new.app.acfun.cn"));
        container.Add(new Cookie("c", "3", "/", "acfun.cn"));

        var names = CookieCompat.GetAllCookiesByHosts(container)
            .Select(cookie => cookie.Name)
            .OrderBy(name => name)
            .ToArray();

        Assert.Equal(["a", "b", "c"], names);
    }
}
