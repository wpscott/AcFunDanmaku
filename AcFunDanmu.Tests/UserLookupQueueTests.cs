using System.Net;
using System.Text;
using AcFunDanmu;
using Xunit;

namespace AcFunDanmu.Tests;

public class UserLookupQueueTests
{
    private const string Cards = """
        {"result":0,"users":[{"id":42,"name":"alice"},{"id":7,"name":"bob"}]}
        """;

    [Fact]
    public async Task BatchesQueuedIdsIntoOneRequest()
    {
        var handler = new StubHandler(Cards);
        using var http = new HttpClient(handler);
        using var cards = new UserCardClient(http);
        var directory = new UserDirectory(cards);
        var queue = new UserLookupQueue(directory, TimeSpan.FromMilliseconds(1));

        using var stop = new CancellationTokenSource();
        var pump = queue.RunAsync(stop.Token);

        queue.Enqueue(42);
        queue.Enqueue(7);

        await WaitUntilAsync(() => directory.TryGet(42, out _) && directory.TryGet(7, out _),
            TestContext.Current.CancellationToken);

        await stop.CancelAsync();
        await pump;

        Assert.Equal(1, handler.Calls);
        Assert.Contains("42", handler.LastBody);
        Assert.Contains("7", handler.LastBody);
        Assert.Equal("alice", directory.Label(42));
        Assert.Equal("bob", directory.Label(7));
    }

    [Fact]
    public void KnownAccountsMakeNoRequest()
    {
        var handler = new StubHandler(Cards);
        using var http = new HttpClient(handler);
        using var cards = new UserCardClient(http);
        var directory = new UserDirectory(cards);
        directory.Remember(42, "alice");
        var queue = new UserLookupQueue(directory);

        queue.Enqueue(42);
        queue.Enqueue(0);

        Assert.Equal(0, handler.Calls);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (condition()) return;

            await Task.Delay(10, cancellationToken);
        }

        Assert.Fail("the queue did not resolve the ids in time");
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
