using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;

namespace AcFunDanmu;

#if !NET5_0_OR_GREATER
/// <summary>Overloads that the .NET Standard 2.1 surface does not carry.</summary>
internal static class Compat
{
    /// <summary>Reads the body; this target has no overload that takes a cancellation token.</summary>
    public static Task<Stream> ReadAsStreamAsync(this HttpContent content, CancellationToken cancellationToken) =>
        content.ReadAsStreamAsync();

    /// <summary>Reads the body as text; this target has no overload that takes a cancellation token.</summary>
    public static Task<string> ReadAsStringAsync(this HttpContent content, CancellationToken cancellationToken) =>
        content.ReadAsStringAsync();
}
#endif

/// <summary>Zlib decoding for the PNG reader.</summary>
internal static class Zlib
{
    /// <summary>Inflates a zlib-wrapped deflate stream.</summary>
    /// <remarks>The two-byte header is skipped; the trailing Adler-32 checksum is left unread.</remarks>
    public static void Inflate(Stream input, Stream output)
    {
        var header = new byte[2];

        if (input.Read(header, 0, 2) != 2) throw new InvalidDataException("Truncated zlib stream.");

        using var deflate = new DeflateStream(input, CompressionMode.Decompress, leaveOpen: true);
        deflate.CopyTo(output);
    }
}

/// <summary>Cipher and encoding helpers that the older target lacks.</summary>
internal static class CryptoCompat
{
    /// <summary>Encrypts with AES-CBC and PKCS#7 padding, writing into <paramref name="destination"/>.</summary>
    public static int EncryptCbc(Aes aes, ReadOnlySpan<byte> plain, ReadOnlySpan<byte> iv, Span<byte> destination)
    {
#if NET6_0_OR_GREATER
        return aes.EncryptCbc(plain, iv, destination, PaddingMode.PKCS7);
#else
        return EncryptCbcFallback(aes, plain, iv, destination);
#endif
    }

    /// <summary>Encrypts with the stream API; this is the path the .NET Standard target runs.</summary>
    internal static int EncryptCbcFallback(Aes aes, ReadOnlySpan<byte> plain, ReadOnlySpan<byte> iv,
        Span<byte> destination)
    {
        aes.Padding = PaddingMode.PKCS7;
        using var encryptor = aes.CreateEncryptor(aes.Key, iv.ToArray());
        var cipher = encryptor.TransformFinalBlock(plain.ToArray(), 0, plain.Length);
        cipher.AsSpan().CopyTo(destination);
        return cipher.Length;
    }

    /// <summary>Decrypts AES-CBC with PKCS#7 padding, writing into <paramref name="destination"/>.</summary>
    public static int DecryptCbc(Aes aes, ReadOnlySpan<byte> cipher, ReadOnlySpan<byte> iv, Span<byte> destination)
    {
#if NET6_0_OR_GREATER
        return aes.DecryptCbc(cipher, iv, destination, PaddingMode.PKCS7);
#else
        return DecryptCbcFallback(aes, cipher, iv, destination);
#endif
    }

    /// <summary>Decrypts with the stream API; this is the path the .NET Standard target runs.</summary>
    internal static int DecryptCbcFallback(Aes aes, ReadOnlySpan<byte> cipher, ReadOnlySpan<byte> iv,
        Span<byte> destination)
    {
        aes.Padding = PaddingMode.PKCS7;
        using var decryptor = aes.CreateDecryptor(aes.Key, iv.ToArray());
        var plain = decryptor.TransformFinalBlock(cipher.ToArray(), 0, cipher.Length);
        plain.AsSpan().CopyTo(destination);
        return plain.Length;
    }

    /// <summary>Base64url without padding.</summary>
    public static string ToBase64Url(ReadOnlySpan<byte> data)
    {
#if NET9_0_OR_GREATER
        return System.Buffers.Text.Base64Url.EncodeToString(data);
#else
        return ToBase64UrlFallback(data);
#endif
    }

    /// <summary>Base64url without padding, for targets without the framework encoder.</summary>
    internal static string ToBase64UrlFallback(ReadOnlySpan<byte> data) =>
        Convert.ToBase64String(data.ToArray()).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>Cookie enumeration for targets that lack <c>CookieContainer.GetAllCookies</c>.</summary>
internal static class CookieCompat
{
    /// <summary>Hosts the client sets cookies for; used only when the container cannot be enumerated directly.</summary>
    private static readonly Uri[] KnownHosts =
    [
        new("https://acfun.cn"),
        new("https://www.acfun.cn"),
        new("https://m.acfun.cn"),
        new("https://id.app.acfun.cn"),
        new("https://api-new.app.acfun.cn"),
        new("https://live.acfun.cn"),
        new("https://api.kuaishouzt.com"),
        new("https://kuaishouzt.com"),
        new("https://csc.m.kuaishou.com"),
    ];

    /// <summary>Every distinct cookie the container holds.</summary>
    public static IReadOnlyList<Cookie> GetAllCookies(CookieContainer container)
    {
#if NET6_0_OR_GREATER
        return container.GetAllCookies().Cast<Cookie>().ToList();
#else
        return GetAllCookiesByHosts(container);
#endif
    }

    /// <summary>Collects the cookies for the known hosts, de-duplicated by name, domain and path.</summary>
    internal static IReadOnlyList<Cookie> GetAllCookiesByHosts(CookieContainer container)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cookies = new List<Cookie>();

        foreach (var host in KnownHosts)
        {
            foreach (Cookie cookie in container.GetCookies(host))
            {
                if (seen.Add($"{cookie.Name}|{cookie.Domain}|{cookie.Path}")) cookies.Add(cookie);
            }
        }

        return cookies;
    }
}
