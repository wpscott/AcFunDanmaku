using System.Net;
using System.Text;
using AcFunDanmu;
using Xunit;

namespace AcFunDanmu.Tests;

public class BadgePollerTests
{
    [Fact]
    public async Task FirstPassRecordsMarksAndPublishesNothing()
    {
        var handler = new RoutingHandler(Page(notifyId: 100, total: 1));
        using var http = new HttpClient(handler);
        using var client = new NotifyClient(http);
        var poller = new BadgePoller(client, categories: [NotifyCategory.Like], interval: TimeSpan.FromMinutes(10));
        var batches = new List<NotifyBatch>();
        poller.Changed += batches.Add;

        await poller.PollOnceAsync(TestContext.Current.CancellationToken);

        Assert.Empty(batches);
        Assert.Equal(100, poller.Marks[NotifyCategory.Like].LastNotifyId);
        await poller.DisposeAsync();
    }

    [Fact]
    public async Task PublishesOnlyItemsNewerThanTheMark()
    {
        var handler = new RoutingHandler(
            Page(notifyId: 100, total: 1),
            Page(notifyId: 101, total: 2));
        using var http = new HttpClient(handler);
        using var client = new NotifyClient(http);
        var poller = new BadgePoller(client, categories: [NotifyCategory.Like], interval: TimeSpan.FromMinutes(10));
        var batches = new List<NotifyBatch>();
        poller.Changed += batches.Add;

        await poller.PollOnceAsync(TestContext.Current.CancellationToken);
        await poller.PollOnceAsync(TestContext.Current.CancellationToken);

        var batch = Assert.Single(batches);
        Assert.Equal(NotifyCategory.Like, batch.Category);
        Assert.Equal(2, batch.TotalCount);
        var item = Assert.Single(batch.Items);
        Assert.Equal(101, item.NotifyId);
        await poller.DisposeAsync();
    }

    [Fact]
    public async Task CountDropPublishesNothing()
    {
        var handler = new RoutingHandler(
            Page(notifyId: 100, total: 5),
            Page(notifyId: 100, total: 4));
        using var http = new HttpClient(handler);
        using var client = new NotifyClient(http);
        var poller = new BadgePoller(client, categories: [NotifyCategory.Comment], interval: TimeSpan.FromMinutes(10));
        var batches = new List<NotifyBatch>();
        poller.Changed += batches.Add;

        await poller.PollOnceAsync(TestContext.Current.CancellationToken);
        await poller.PollOnceAsync(TestContext.Current.CancellationToken);

        Assert.Empty(batches);
        await poller.DisposeAsync();
    }

    [Fact]
    public async Task RedactedPollerHidesSenders()
    {
        var handler = new RoutingHandler(Page(notifyId: 100, total: 1), Page(notifyId: 101, total: 2));
        using var http = new HttpClient(handler);
        using var client = new NotifyClient(http);
        var poller = new BadgePoller(client, categories: [NotifyCategory.Like], interval: TimeSpan.FromMinutes(10))
        {
            Redact = true,
        };
        var batches = new List<NotifyBatch>();
        poller.Changed += batches.Add;

        await poller.PollOnceAsync(TestContext.Current.CancellationToken);
        await poller.PollOnceAsync(TestContext.Current.CancellationToken);

        var batch = Assert.Single(batches);
        var item = Assert.Single(batch.Items);
        Assert.Equal(101, item.NotifyId);
        Assert.Equal(0, item.UserId);
        Assert.Equal(string.Empty, item.UserName);
        Assert.Equal(string.Empty, item.Avatar);
        await poller.DisposeAsync();
    }
    [Fact]
    public async Task PollsCategoriesConcurrently()
    {
        var handler = new SlowHandler(TimeSpan.FromMilliseconds(80));
        using var http = new HttpClient(handler);
        using var client = new NotifyClient(http);
        var poller = new BadgePoller(client, categories: [NotifyCategory.Like, NotifyCategory.Comment,
            NotifyCategory.At], interval: TimeSpan.FromMinutes(10));

        await poller.PollOnceAsync(TestContext.Current.CancellationToken);

        Assert.True(handler.MaxConcurrency >= 2, $"expected parallel requests, saw {handler.MaxConcurrency}");
        await poller.DisposeAsync();
    }

    [Fact]
    public async Task OneRejectedCategoryDoesNotStopTheOthers()
    {
        var handler = new RoutingHandler(Page(notifyId: 100, total: 1));
        handler.Reject(NotifyCategory.At);
        using var http = new HttpClient(handler);
        using var client = new NotifyClient(http);
        var poller = new BadgePoller(client, categories: [NotifyCategory.Like, NotifyCategory.At],
            interval: TimeSpan.FromMinutes(10));
        var failures = new List<(NotifyCategory Category, Exception Error)>();
        poller.Failed += (category, error) => failures.Add((category, error));

        await poller.PollOnceAsync(TestContext.Current.CancellationToken);

        var failure = Assert.Single(failures);
        Assert.Equal(NotifyCategory.At, failure.Category);
        Assert.IsType<NotifyAuthRequiredException>(failure.Error);
        Assert.True(poller.Marks.ContainsKey(NotifyCategory.Like));
        await poller.DisposeAsync();
    }

    private static string Page(long notifyId, int total) =>
        """
        {"result":0,"totalCount":__TOTAL__,"pCursor":null,"customNotifies":[{"version":1,
          "content":{"notifyId":__ID__,"notifyType":3,"timestamp":__TS__,
          "userId":42,"userName":"alice","extData":{"text":"x"}}}]}
        """
        .Replace("__TOTAL__", total.ToString())
        .Replace("__ID__", notifyId.ToString())
        .Replace("__TS__", (1700 + notifyId).ToString());
    private sealed class RoutingHandler(params string[] pages) : HttpMessageHandler
    {
        private readonly Queue<string> _pages = new(pages);
        private readonly HashSet<int> _rejected = [];

        public void Reject(NotifyCategory category) => _rejected.Add((int)category);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var query = request.RequestUri!.Query;
            var category = int.Parse(query.Substring(query.IndexOf("type=", StringComparison.Ordinal) + 5)
                .Split('&')[0]);

            if (_rejected.Contains(category))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json"),
                });
            }

            var body = _pages.Count > 0 ? _pages.Dequeue() : """{"result":0,"totalCount":0}""";

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class SlowHandler(TimeSpan delay) : HttpMessageHandler
    {
        private int _active;

        public int MaxConcurrency { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var active = Interlocked.Increment(ref _active);
            MaxConcurrency = Math.Max(MaxConcurrency, active);

            try
            {
                await Task.Delay(delay, cancellationToken);

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"result":0,"totalCount":0}""", Encoding.UTF8, "application/json"),
                };
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }
    }
}
