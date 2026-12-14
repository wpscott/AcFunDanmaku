using System.Net;
using System.Text;
using AcFunDanmu;
using Xunit;

namespace AcFunDanmu.Tests;

public class UserCardClientTests
{
    private const string TwoUsers = """
        {"result":0,"users":[
          {"id":42,"name":"alice","headUrl":"https://example.test/a.png","verifiedType":1,"signature":"hi"},
          {"id":7,"name":"bob"}]}
        """;

    [Fact]
    public async Task ResolvesNamesAvatarsAndBadges()
    {
        var handler = new StubHandler(TwoUsers);
        using var http = new HttpClient(handler);
        using var client = new UserCardClient(http);

        var cards = await client.GetAsync([42, 7, 42, 0], TestContext.Current.CancellationToken);

        Assert.Equal("alice", cards[42].Name);
        Assert.Equal("https://example.test/a.png", cards[42].HeadUrl);
        Assert.Equal(1, cards[42].VerifiedType);
        Assert.Equal("hi", cards[42].Signature);
        Assert.Equal("bob", cards[7].Name);
        Assert.Equal(2, cards.Count);
        Assert.Equal("ids=42%2C7", handler.LastBody);
    }

    [Fact]
    public async Task RequestsNothingWhenNoIdsAreGiven()
    {
        var handler = new StubHandler("{}");
        using var http = new HttpClient(handler);
        using var client = new UserCardClient(http);

        var cards = await client.GetAsync([], TestContext.Current.CancellationToken);

        Assert.Empty(cards);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task KeepsGoingWhenTheResponseIsNotJson()
    {
        var handler = new StubHandler("<html>not json</html>");
        using var http = new HttpClient(handler);
        using var client = new UserCardClient(http);

        var cards = await client.GetAsync([42], TestContext.Current.CancellationToken);

        Assert.Empty(cards);
        Assert.Equal(1, handler.Calls);
    }

    private sealed class StubHandler(string body) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        public string LastBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Calls++;
            LastBody = await request.Content!.ReadAsStringAsync(cancellationToken);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        }
    }
}
