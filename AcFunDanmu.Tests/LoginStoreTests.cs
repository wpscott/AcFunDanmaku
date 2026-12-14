using AcFunDanmu;
using System.Net;
using Xunit;

namespace AcFunDanmu.Tests;

/// <summary>
/// Covers the saved-login file: round trip, corruption, and the cookie rebuild.
/// </summary>
/// <remarks>
/// A corrupt or missing file must return null rather than throw, because the caller's fallback is a QR code and
/// an exception there would stop the login instead of prompting for a scan.
/// </remarks>
public sealed class LoginStoreTests
{
    // The sandbox denies writes outside the workspace, so fixtures live beside the test binary instead of %TEMP%.
    private static string TempPath() =>
        Path.Combine(AppContext.BaseDirectory, "login-store-tests", $"acfun-login-{Guid.NewGuid():N}.json");

    [Fact]
    public void SaveReportsFailureInsteadOfThrowing()
    {
        var blocker = Path.Combine(AppContext.BaseDirectory, "login-store-tests", $"blocker-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.GetDirectoryName(blocker)!);
        File.WriteAllText(blocker, "a file blocks the directory");

        // The parent is a file, so the store cannot create the directory.
        Assert.False(LoginStore.Save(new CookieContainer(), 1, Path.Combine(blocker, "login.json")));
    }
    [Fact]
    public void DefaultPathHonoursTheOverride()
    {
        var original = Environment.GetEnvironmentVariable("ACFUN_LOGIN_PATH");
        var custom = TempPath();
        try
        {
            Environment.SetEnvironmentVariable("ACFUN_LOGIN_PATH", custom);
            Assert.Equal(custom, LoginStore.DefaultPath);

            Environment.SetEnvironmentVariable("ACFUN_LOGIN_PATH", null);
            Assert.EndsWith(Path.Combine("AcFunDanmaku", "login.json"), LoginStore.DefaultPath);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ACFUN_LOGIN_PATH", original);
        }
    }
    [Fact]
    public void RoundTripsTheCookies()
    {
        var path = TempPath();
        try
        {
            var cookies = new CookieContainer();
            cookies.Add(new Cookie("acPassToken", "token-value", "/", ".acfun.cn")
            {
                Expires = DateTime.UtcNow.AddDays(30),
                Secure = true,
            });
            cookies.Add(new Cookie("acfun.midground.api_st", "st-value", "/", ".acfun.cn"));

            Assert.True(LoginStore.Save(cookies, 74736158, path));
            var loaded = LoginStore.Load(path);

            Assert.NotNull(loaded);
            Assert.Equal(74736158, loaded.UserId);
            Assert.Equal(2, loaded.Cookies.Count);
            Assert.True(loaded.SavedAt > 0);

            var rebuilt = LoginStore.ToContainer(loaded);
            var restored = rebuilt.GetAllCookies().Cast<Cookie>().ToList();

            var passToken = Assert.Single(restored, c => c.Name == "acPassToken");
            Assert.Equal("token-value", passToken.Value);
            Assert.Equal(".acfun.cn", passToken.Domain);
            Assert.True(passToken.Secure);
            Assert.True(passToken.Expires > DateTime.UtcNow.AddDays(20));

            var sessionCookie = Assert.Single(restored, c => c.Name == "acfun.midground.api_st");
            Assert.Equal(DateTime.MinValue, sessionCookie.Expires); // written as 0, read back as a session cookie
        }
        finally
        {
            LoginStore.Clear(path);
        }
    }

    [Fact]
    public void MissingFileLoadsAsNull()
    {
        Assert.Null(LoginStore.Load(TempPath()));
    }

    [Fact]
    public void CorruptFileLoadsAsNull()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, "{ this is not json");
            Assert.Null(LoginStore.Load(path));
        }
        finally
        {
            LoginStore.Clear(path);
        }
    }

    [Fact]
    public void EmptyCookieListLoadsAsNull()
    {
        var path = TempPath();
        try
        {
            File.WriteAllText(path, """{"userId":1,"savedAt":1,"cookies":[]}""");
            Assert.Null(LoginStore.Load(path));
        }
        finally
        {
            LoginStore.Clear(path);
        }
    }

    [Fact]
    public void ClearRemovesTheFile()
    {
        var path = TempPath();
        var cookies = new CookieContainer();
        cookies.Add(new Cookie("a", "b", "/", ".acfun.cn"));

        Assert.True(LoginStore.Save(cookies, 1, path));
        Assert.True(File.Exists(path));

        LoginStore.Clear(path);
        Assert.False(File.Exists(path));

        LoginStore.Clear(path); // clearing twice is not an error
    }
    [Fact]
    public void SkipsWritingUnchangedCookies()
    {
        var path = TempPath();
        try
        {
            var cookies = new CookieContainer();
            cookies.Add(new Cookie("acPasstoken", "one", "/", ".acfun.cn") { Secure = true });

            Assert.True(LoginStore.Save(cookies, 7, path));
            var first = File.ReadAllBytes(path);

            Assert.True(LoginStore.Save(cookies, 7, path));

            Assert.Equal(first, File.ReadAllBytes(path));
        }
        finally
        {
            LoginStore.Clear(path);
        }
    }

    [Fact]
    public void WritesWhenACookieValueChanges()
    {
        var path = TempPath();
        try
        {
            var first = new CookieContainer();
            first.Add(new Cookie("acPasstoken", "one", "/", ".acfun.cn"));
            Assert.True(LoginStore.Save(first, 7, path));

            var second = new CookieContainer();
            second.Add(new Cookie("acPasstoken", "two", "/", ".acfun.cn"));
            Assert.True(LoginStore.Save(second, 7, path));

            var stored = LoginStore.Load(path);
            Assert.NotNull(stored);
            Assert.Equal("two", Assert.Single(stored!.Cookies).Value);
        }
        finally
        {
            LoginStore.Clear(path);
        }
    }

    [Fact]
    public void SortsCookiesBeforeWriting()
    {
        var path = TempPath();
        try
        {
            var cookies = new CookieContainer();
            cookies.Add(new Cookie("b", "2", "/", ".acfun.cn"));
            cookies.Add(new Cookie("a", "1", "/", ".acfun.cn"));

            Assert.True(LoginStore.Save(cookies, 7, path));

            var stored = LoginStore.Load(path);
            Assert.NotNull(stored);
            Assert.Equal(["a", "b"], stored!.Cookies.Select(cookie => cookie.Name));
        }
        finally
        {
            LoginStore.Clear(path);
        }
    }
}
