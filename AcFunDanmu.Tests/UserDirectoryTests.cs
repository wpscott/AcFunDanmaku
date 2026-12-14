using System.Net;
using System.Text;
using AcFunDanmu;
using Xunit;

namespace AcFunDanmu.Tests;

public class UserDirectoryTests
{
    private const string TwoUsers = """
        {"result":0,"users":[{"id":42,"name":"alice","headUrl":"https://example.test/a.png"},{"id":7,"name":"bob"}]}
        """;

    [Fact]
    public void RemembersWhatTheLiveSocketReported()
    {
        var directory = new UserDirectory();

        directory.Remember(5, "carol", "https://example.test/c.png");

        Assert.True(directory.TryGet(5, out var profile));
        Assert.Equal("carol", profile.Name);
        Assert.Equal("https://example.test/c.png", profile.HeadUrl);
        Assert.Equal("carol", directory.Label(5));
    }

    [Fact]
    public void FallsBackToTheIdForUnknownAccounts()
    {
        var directory = new UserDirectory();

        Assert.Equal("99", directory.Label(99));
        Assert.False(directory.TryGet(99, out _));
    }

    [Fact]
    public async Task ResolvesOnlyTheMissingAccounts()
    {
        var handler = new StubHandler(TwoUsers);
        using var http = new HttpClient(handler);
        using var cards = new UserCardClient(http);
        var directory = new UserDirectory(cards);
        directory.Remember(42, "from-live");

        await directory.ResolveAsync([42, 7], TestContext.Current.CancellationToken);

        Assert.Equal("from-live", directory.Label(42));
        Assert.Equal("bob", directory.Label(7));
        Assert.Equal("ids=7", handler.LastBody);
    }

    [Fact]
    public async Task SecondLookupInsideTheWindowDoesNotCallTheApi()
    {
        var handler = new StubHandler(TwoUsers);
        using var http = new HttpClient(handler);
        using var cards = new UserCardClient(http);
        var directory = new UserDirectory(cards);

        await directory.ResolveAsync([42], TestContext.Current.CancellationToken);
        await directory.ResolveAsync([42], TestContext.Current.CancellationToken);

        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task RefetchesAfterTheRefreshWindow()
    {
        var handler = new StubHandler(TwoUsers);
        using var http = new HttpClient(handler);
        using var cards = new UserCardClient(http);
        var directory = new UserDirectory(cards, TimeSpan.FromMilliseconds(1));

        await directory.ResolveAsync([42], TestContext.Current.CancellationToken);

        handler.Body = """{"result":0,"users":[{"id":42,"name":"alice-renamed","headUrl":"https://example.test/b.png"}]}""";
        await Task.Delay(20, TestContext.Current.CancellationToken);

        await directory.ResolveAsync([42], TestContext.Current.CancellationToken);

        Assert.Equal("alice-renamed", directory.Label(42));
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task RememberKeepsTheKnownAvatar()
    {
        var handler = new StubHandler(TwoUsers);
        using var http = new HttpClient(handler);
        using var cards = new UserCardClient(http);
        var directory = new UserDirectory(cards);

        await directory.ResolveAsync([42], TestContext.Current.CancellationToken);
        directory.Remember(42, "alice-new");

        Assert.True(directory.TryGet(42, out var profile));
        Assert.Equal("alice-new", profile.Name);
        Assert.Equal("https://example.test/a.png", profile.HeadUrl);
    }

    private sealed class StubHandler(string body) : HttpMessageHandler
    {
        public string Body { get; set; } = body;

        public int Calls { get; private set; }

        public string LastBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Calls++;
            LastBody = await request.Content!.ReadAsStringAsync(cancellationToken);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Body, Encoding.UTF8, "application/json"),
            };
        }
    }
}
