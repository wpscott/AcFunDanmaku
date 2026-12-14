using System.Net;
using System.Text;
using AcFunDanmu;
using Xunit;

namespace AcFunDanmu.Tests;

public class NotifyClientTests
{
    private const string RichPage = """
        {"result":0,"totalCount":21,"pCursor":"next","customNotifies":[
          {"version":1,"content":{"notifyId":900,"notifyType":3,"timestamp":1700,
            "userId":42,"userName":"alice","userImg":"https://example.test/a.png",
            "resourceId":7,"resourceType":10,"extData":{"text":"liked your post"}}}]}
        """;

    private const string OldPage = """
        {"result":0,"totalCount":5,"pCursor":"no_more","notifies":[
          {"notifyId":800,"notifyType":9,"timestamp":1600,"userId":7,
           "userName":"bob","userImg":"https://example.test/b.png",
           "resourceId":8,"resourceType":2,"commentContent":"reply text"}]}
        """;

    [Fact]
    public async Task ParsesTheRichShape()
    {
        var handler = new StubHandler(RichPage);
        using var http = new HttpClient(handler);
        using var client = new NotifyClient(http);

        var page = await client.GetPageAsync(NotifyCategory.Like, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(21, page.TotalCount);
        Assert.Equal("next", page.Cursor);
        var item = Assert.Single(page.Items);
        Assert.Equal(900, item.NotifyId);
        Assert.Equal(3, item.NotifyType);
        Assert.Equal(42, item.UserId);
        Assert.Equal("alice", item.UserName);
        Assert.Equal("liked your post", item.Text);
        Assert.Equal(7, item.ResourceId);
    }

    [Fact]
    public void RedactedDropsTheSenderAndKeepsTheAction()
    {
        var item = new NotifyItem(1, 3, 1000, 42, "alice", "https://example.test/a.png", 7, 10,
            "threw you bananas", 10, "peach");

        var redacted = item.Redacted();

        Assert.Equal(0, redacted.UserId);
        Assert.Equal(string.Empty, redacted.UserName);
        Assert.Equal(string.Empty, redacted.Avatar);
        Assert.Equal(3, redacted.NotifyType);
        Assert.Equal(1000, redacted.Timestamp);
        Assert.Equal("threw you bananas", redacted.Text);
    }

    [Fact]
    public async Task ParsesSegmentedContent()
    {
        const string banana = """
            {"result":0,"totalCount":5,"customNotifies":[{"version":1,"content":{
              "notifyId":700,"notifyType":3,"timestamp":1500,"userId":42,"userName":"alice",
              "contentData":[{"type":0,"content":"alice"},{"type":1,"href":"/v/ac1","content":"a video"},
                             {"type":0,"content":"threw you bananas"}]}}]}
            """;
        var handler = new StubHandler(banana);
        using var http = new HttpClient(handler);
        using var client = new NotifyClient(http);

        var page = await client.GetPageAsync(NotifyCategory.Gift, cancellationToken: TestContext.Current.CancellationToken);

        var item = Assert.Single(page.Items);
        Assert.Equal("alice a video threw you bananas", item.Text);
        Assert.Equal(3, item.NotifyType);
    }

    [Fact]
    public async Task ParsesRewardNotificationsWithTheirCurrency()
    {
        const string reward = """
            {"result":0,"totalCount":1,"notifies":[{"notifyId":50,"notifyType":18,"timestamp":1300,
              "userId":42,"userName":"alice","giftCount":50,"giftId":"peach",
              "notifyContent":"visited your page and threw 50 peaches"}]}
            """;
        var handler = new StubHandler(reward);
        using var http = new HttpClient(handler);
        using var client = new NotifyClient(http);

        var page = await client.GetPageAsync(NotifyCategory.System, cancellationToken: TestContext.Current.CancellationToken);

        var item = Assert.Single(page.Items);
        Assert.Equal(18, item.NotifyType);
        Assert.Equal(50, item.GiftCount);
        Assert.Equal("peach", item.GiftId);
        Assert.Equal("visited your page and threw 50 peaches", item.Text);
    }

    [Fact]
    public async Task ParsesTheOldShape()
    {
        var handler = new StubHandler(OldPage);
        using var http = new HttpClient(handler);
        using var client = new NotifyClient(http);

        var page = await client.GetPageAsync(NotifyCategory.System, cancellationToken: TestContext.Current.CancellationToken);

        var item = Assert.Single(page.Items);
        Assert.Equal(800, item.NotifyId);
        Assert.Equal("bob", item.UserName);
        Assert.Equal("reply text", item.Text);
        Assert.Null(page.Cursor);
    }

    [Fact]
    public async Task SendsTheCategoryAndCursor()
    {
        var handler = new StubHandler(RichPage);
        using var http = new HttpClient(handler);
        using var client = new NotifyClient(http);

        await client.GetPageAsync(NotifyCategory.At, "abc def", TestContext.Current.CancellationToken);

        Assert.Contains("type=4", handler.LastUri!.Query);
        Assert.Contains("pCursor=abc%20def", handler.LastUri.Query);
    }

    [Fact]
    public async Task ReportsRejectedCookies()
    {
        var handler = new StubHandler("{}", HttpStatusCode.Unauthorized);
        using var http = new HttpClient(handler);
        using var client = new NotifyClient(http);

        await Assert.ThrowsAsync<NotifyAuthRequiredException>(() =>
            client.GetPageAsync(NotifyCategory.Like, cancellationToken: TestContext.Current.CancellationToken));
    }

    private sealed class StubHandler(string body, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public Uri? LastUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri;

            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }
}
