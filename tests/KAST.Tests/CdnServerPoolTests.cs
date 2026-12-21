using KAST.Infrastructure.Services;
using KAST.Infrastructure.Steam;
using Microsoft.Extensions.Logging;
using NSubstitute;
using SteamKit2;
using SteamKit2.CDN;

namespace KAST.Tests;

public class CdnServerPoolTests
{
    [Fact]
    public void ReturnServer_NonFaulty_CanBeRetrievedByGetServer()
    {
        using var parent = new CancellationTokenSource();
        parent.Cancel(); // prevent monitor loop from doing any refill work

        var steamClient = new SteamClient();
        var steamContent = steamClient.GetHandler<SteamContent>();
        Assert.NotNull(steamContent);

        var logger = Substitute.For<ILogger>();
        using var pool = new CdnServerPool(steamClient, steamContent!, logger, new OutputSanitizer(), parent.Token);

        var server = CreateServerStub();
        pool.ReturnServer(server, isFaulty: false);

        var result = pool.GetServer(CancellationToken.None);

        Assert.Same(server, result);
    }

    [Fact]
    public void ReturnServer_Faulty_IsDiscarded()
    {
        using var parent = new CancellationTokenSource();
        parent.Cancel();

        var steamClient = new SteamClient();
        var steamContent = steamClient.GetHandler<SteamContent>();
        Assert.NotNull(steamContent);

        var logger = Substitute.For<ILogger>();
        using var pool = new CdnServerPool(steamClient, steamContent!, logger, new OutputSanitizer(), parent.Token);

        var server = CreateServerStub();
        pool.ReturnServer(server, isFaulty: true);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.Throws<OperationCanceledException>(() => pool.GetServer(cancelled.Token));
    }

    [Fact]
    public void GetServer_WhenEmpty_AndTokenCancelled_ThrowsOperationCanceled()
    {
        using var parent = new CancellationTokenSource();
        parent.Cancel();

        var steamClient = new SteamClient();
        var steamContent = steamClient.GetHandler<SteamContent>();
        Assert.NotNull(steamContent);

        var logger = Substitute.For<ILogger>();
        using var pool = new CdnServerPool(steamClient, steamContent!, logger, new OutputSanitizer(), parent.Token);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.Throws<OperationCanceledException>(() => pool.GetServer(cancelled.Token));
    }

    [Fact]
    public void IsRateLimited_MatchesWrappedSteamKitWebRequestException()
    {
        var inner = CreateWebRequestException(System.Net.HttpStatusCode.TooManyRequests);
        var wrapped = new InvalidOperationException("outer", inner);

        Assert.True(CdnServerPool.IsRateLimited(wrapped));
    }

    [Fact]
    public void IsRateLimited_MatchesTooManyRequestsMessage()
    {
        Assert.True(CdnServerPool.IsRateLimited(new HttpRequestException("HTTP 429 Too Many Requests")));
    }

    [Theory]
    [InlineData("expected 5031 bytes but received 4290")]
    [InlineData("connection reset")]
    public void IsRateLimited_IgnoresIncidentalDigits(string message)
    {
        Assert.False(CdnServerPool.IsRateLimited(new IOException(message)));
    }

    [Fact]
    public void Repoint_PinsEveryRequestToChosenServer()
    {
        using var pool = CreateIdlePool();
        pool.ReturnServer(CreateServerStub(), isFaulty: false);

        Server pinned = new System.Net.DnsEndPoint("cache1-test.steamcontent.com", 443);
        pool.Repoint(pinned);

        Assert.Equal("cache1-test.steamcontent.com", pool.PinnedHost);
        Assert.Equal(Server.ConnectionProtocol.HTTPS, pinned.Protocol); // hand-typed hosts go over HTTPS
        Assert.Same(pinned, pool.GetServer(CancellationToken.None));
        Assert.Same(pinned, pool.GetServer(CancellationToken.None));
    }

    [Fact]
    public void Repoint_CancelsPreviousRouteToken_AndIssuesFreshOne()
    {
        using var pool = CreateIdlePool();
        var before = pool.RouteToken;

        pool.Repoint(new System.Net.DnsEndPoint("cache1-test.steamcontent.com", 443));

        Assert.True(before.IsCancellationRequested);
        Assert.False(pool.RouteToken.IsCancellationRequested);
    }

    [Fact]
    public void Repoint_DropsCachedServers_AndStaleReturnsStayOut()
    {
        using var pool = CreateIdlePool();
        var stale = CreateServerStub();
        pool.ReturnServer(stale, isFaulty: false);
        var oldRoute = pool.RouteToken;

        pool.Repoint(new System.Net.DnsEndPoint("cache1-test.steamcontent.com", 443));
        pool.Repoint(null); // back to automatic

        // A request that started on the old route finishes and returns its server
        pool.ReturnServer(stale, isFaulty: false, oldRoute);

        Assert.Null(pool.PinnedHost);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => pool.GetServer(cancelled.Token));
    }

    [Fact]
    public void ReturnServer_FaultyPinnedServer_IsKept()
    {
        using var pool = CreateIdlePool();
        Server pinned = new System.Net.DnsEndPoint("cache1-test.steamcontent.com", 443);
        pool.Repoint(pinned);

        pool.ReturnServer(pinned, isFaulty: true, pool.RouteToken);

        Assert.Same(pinned, pool.GetServer(CancellationToken.None));
    }

    private static CdnServerPool CreateIdlePool()
    {
        using var parent = new CancellationTokenSource();
        parent.Cancel(); // keep the monitor from contacting Steam
        var steamClient = new SteamClient();
        var steamContent = steamClient.GetHandler<SteamContent>()!;
        return new CdnServerPool(steamClient, steamContent, Substitute.For<ILogger>(), new OutputSanitizer(), parent.Token);
    }

    private static SteamKitWebRequestException CreateWebRequestException(System.Net.HttpStatusCode statusCode)
    {
        using var response = new HttpResponseMessage(statusCode);
        return new SteamKitWebRequestException("request failed", response);
    }

    private static Server CreateServerStub()
    {
        var server = (Server)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Server));

        var hostProp = typeof(Server).GetProperty("Host");
        if (hostProp is { CanWrite: true })
            hostProp.SetValue(server, "test-cdn-host");

        return server;
    }
}
