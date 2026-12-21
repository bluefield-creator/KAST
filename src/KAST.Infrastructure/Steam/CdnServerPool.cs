using System.Collections.Concurrent;
using System.Diagnostics;
using KAST.Core.Interfaces;
using KAST.Infrastructure.Telemetry;
using Microsoft.Extensions.Logging;
using SteamKit2;
using SteamKit2.CDN;

namespace KAST.Infrastructure.Steam;

/// <summary>
/// Self-replenishing pool of CDN servers for Arma 3 content downloads.
///
/// Inspired by the BytexDigital.Steam pool pattern, but stripped down to
/// what KAST actually needs (single-app, single-OS):
///
/// - Proven-good servers are pushed to a <see cref="ConcurrentStack{T}"/> and
///   reused first so we keep hitting fast, local servers.
/// - Faulty servers are permanently discarded instead of cycled back into
///   rotation — the key advantage over a simple round-robin index.
/// - A background task keeps the pool populated above a minimum threshold and
///   automatically re-discovers servers after a disconnect.
/// - Uses <see cref="ContentServerDirectoryService.LoadAsync"/> with the cell ID
///   received at login so Steam routes us to geographically close CDN nodes.
/// </summary>
internal sealed class CdnServerPool : IDisposable
{
    private const int MinimumPoolSize = 10;
    private const int AcquisitionTimeoutMs = 10_000;

    private readonly SteamClient _steamClient;
    private readonly SteamContent _steamContent;
    private readonly ILogger _logger;
    private readonly IOutputSanitizer _sanitizer;
    private readonly CancellationTokenSource _cts;

    // Proven-good servers from the current session — consumed first (LIFO)
    private readonly ConcurrentStack<Server> _proven = new();

    // Freshly discovered servers waiting to be used — fallback supply
    private readonly BlockingCollection<Server> _available = new();

    // Signals the monitor that the pool has dropped below minimum.
    // Semaphore with max count 1 acts as an async-awaitable auto-reset event.
    private readonly SemaphoreSlim _refillNeeded = new(initialCount: 1, maxCount: 1);

    private readonly Task _monitorTask;

    // Admin-chosen server (Settings → General → Download server). When set, every
    // request goes to it and the automatic supply above is bypassed.
    private volatile Server? _pinned;

    // Cancelled whenever the pool is re-pointed so requests still in flight on
    // the previous server(s) abort and retry against the new route.
    private CancellationTokenSource _routeCts = new();

    /// <summary>
    /// Steam cell ID captured from <c>LoggedOnCallback</c>.
    /// Steam uses this to return geographically close CDN servers.
    /// </summary>
    public uint CellId { get; set; }

    public CdnServerPool(
        SteamClient steamClient,
        SteamContent steamContent,
        ILogger logger,
        IOutputSanitizer sanitizer,
        CancellationToken parentCt = default)
    {
        _steamClient = steamClient;
        _steamContent = steamContent;
        _logger = logger;
        _sanitizer = sanitizer;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(parentCt);
        _monitorTask = Task.Run(MonitorAsync, parentCt);
    }

    // ── Public API ────────────────────────────────────────────────────────────

    /// <summary>The host every request is pinned to, or <c>null</c> for automatic selection.</summary>
    public string? PinnedHost => _pinned?.Host;

    /// <summary>
    /// Token for the current route. It is cancelled by <see cref="Repoint"/>, so a
    /// request started before the switch can abandon its old server and retry on
    /// the new one. Capture it <em>before</em> calling <see cref="GetServer"/>.
    /// </summary>
    public CancellationToken RouteToken => Volatile.Read(ref _routeCts).Token;

    /// <summary>
    /// Points the pool at <paramref name="pinned"/> (or back to automatic selection
    /// when <c>null</c>). Every cached server is dropped and requests in flight are
    /// signalled through <see cref="RouteToken"/> to retry on the new route.
    /// </summary>
    public void Repoint(Server? pinned)
    {
        _pinned = pinned;

        while (_proven.TryPop(out _)) { }
        while (_available.TryTake(out _)) { }

        var previous = Interlocked.Exchange(ref _routeCts, new CancellationTokenSource());
        // Not disposed: downloads may still be registering on its token. A CTS
        // without timers holds no unmanaged resources, so the GC reclaims it.
        previous.Cancel();

        _logger.LogInformation("CDN pool re-pointed to {Route}", pinned?.Host ?? "automatic selection");

        if (pinned is null)
            SignalRefill();
    }

    /// <summary>
    /// Retrieves a server from the pool.
    /// Prefers proven-good servers from the current session.
    /// Blocks until a server becomes available, the acquisition times out, or
    /// <paramref name="ct"/> is cancelled.
    /// </summary>
    public Server GetServer(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // Admin override: one server serves everything, and it is never discarded
        if (_pinned is { } pinned)
            return pinned;

        // Fast path: take a proven-good server from the current session
        if (_proven.TryPop(out var proven))
            return proven;

        // Signal the monitor we are running low
        if (_available.Count < MinimumPoolSize)
            SignalRefill();

        // Bounded wait: when Steam is unreachable (disconnect, rate limiting)
        // nothing will arrive — surface a clean timeout instead of hanging.
        if (!_available.TryTake(out var server, AcquisitionTimeoutMs, ct))
            throw new TimeoutException("No CDN server available within the acquisition timeout.");

        return server;
    }

    /// <summary>
    /// Returns a server to the pool after use.
    /// <para>
    /// If <paramref name="isFaulty"/> is <c>true</c> the server is permanently
    /// discarded so subsequent downloads never hit it again in this session.
    /// Otherwise it is pushed to the proven stack for immediate reuse.
    /// </para>
    /// </summary>
    public void ReturnServer(Server server, bool isFaulty) => ReturnServer(server, isFaulty, default);

    /// <summary>
    /// Returns a server obtained while <paramref name="routeToken"/> was the current
    /// <see cref="RouteToken"/>. A server from a route that has since been replaced
    /// is dropped, so the old region never leaks back into rotation.
    /// </summary>
    public void ReturnServer(Server server, bool isFaulty, CancellationToken routeToken)
    {
        if (routeToken.IsCancellationRequested)
            return;

        if (_pinned is not null)
        {
            if (isFaulty)
                _logger.LogDebug("Pinned CDN server {Host} failed a request; keeping it as the admin chose", server.Host);
            return;
        }

        if (isFaulty)
        {
            _logger.LogDebug("Discarding faulty CDN server: {Host}", server.Host);
            // Do not return it — it stays out of the pool permanently
            return;
        }

        _proven.Push(server);
    }

    private void SignalRefill()
    {
        try
        {
            _refillNeeded.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already signalled — auto-reset semantics
        }
        catch (ObjectDisposedException)
        {
            // Pool is shutting down
        }
    }

    // ── Background monitor ────────────────────────────────────────────────────

    private async Task MonitorAsync()
    {
        int throttleSeconds = 0;

        while (!_cts.Token.IsCancellationRequested)
        {
            try
            {
                // Sleep up to 5 s between checks; wake early if the pool dips below minimum
                await _refillNeeded.WaitAsync(TimeSpan.FromSeconds(5), _cts.Token);

                if (_cts.Token.IsCancellationRequested)
                    break;

                if (_pinned is not null || _available.Count >= MinimumPoolSize)
                    continue;

                _logger.LogDebug("CDN pool below minimum ({Count}/{Min}) — refilling (cell {Cell})",
                    _available.Count, MinimumPoolSize, CellId);

                if (throttleSeconds > 0)
                    await Task.Delay(TimeSpan.FromSeconds(throttleSeconds), _cts.Token);

                using var refillActivity = KastActivitySources.Steam.StartActivity(
                    "kast.steam.cdn_pool.refill", ActivityKind.Internal);
                refillActivity?.SetTag("cdn.cell_id", CellId);
                refillActivity?.SetTag("cdn.pool_size_before", _available.Count);

                try
                {

                    // Use ContentServerDirectoryService with our cell ID so Steam routes to
                    // the closest CDN nodes (the same API BytexDigital uses)
                    IReadOnlyCollection<Server> servers;
                    try
                    {
                        servers = await ContentServerDirectoryService.LoadAsync(
                            _steamClient.Configuration,
                            CellId,
                            _cts.Token);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // Fallback: use the SteamContent handler (does not carry cell ID hint
                        // but always works, even before the cell ID is known).
                        // GetServersForSteamPipe accepts no token, so bail out first if
                        // the pool is being torn down.
                        _cts.Token.ThrowIfCancellationRequested();
                        servers = await _steamContent.GetServersForSteamPipe();
                    }

                    if (servers.Count == 0)
                    {
                        _logger.LogWarning("CDN server discovery returned no results — will retry");
                        continue;
                    }

                    var sorted = servers
                        .Where(s => s.Type is "CDN" or "SteamCache")
                        .OrderBy(s => s.WeightedLoad)
                        .ToList();

                    // The admin may have pinned a server while discovery was running
                    if (_pinned is not null)
                        continue;

                    foreach (var s in sorted)
                        _available.Add(s, _cts.Token);

                    // Successful refill — release any accumulated rate-limit backoff
                    throttleSeconds = 0;

                    _logger.LogInformation("CDN pool refilled with {Count} servers (cell {Cell}, best: {Host})",
                        sorted.Count, CellId, sorted.FirstOrDefault()?.Host ?? "none");

                    refillActivity?.SetTag("cdn.servers_added", sorted.Count);
                    refillActivity?.SetTag("cdn.best_server", sorted.FirstOrDefault()?.Host ?? "none");
                    refillActivity?.SetTag("cdn.pool_size_after", _available.Count);
                }
                catch (Exception refillEx) when (refillEx is not OperationCanceledException)
                {
                    var safeMessage = _sanitizer.Sanitize(refillEx.Message);
                    refillActivity?.SetStatus(ActivityStatusCode.Error, safeMessage);
                    refillActivity?.AddEvent(new ActivityEvent("exception", tags: new ActivityTagsCollection
                    {
                        ["exception.type"]    = refillEx.GetType().Name,
                        ["exception.message"] = safeMessage
                    }));
                    throw;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex) when (IsRateLimited(ex))
            {
                throttleSeconds = Math.Min(throttleSeconds + 5, 60);
                _logger.LogWarning("CDN directory rate-limited — backing off {Sec}s", throttleSeconds);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "CDN pool monitor error — will retry");
                try { await Task.Delay(TimeSpan.FromSeconds(5), _cts.Token); } catch { break; }
            }
        }
    }

    internal static bool IsRateLimited(Exception ex)
    {
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is SteamKitWebRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests })
                return true;
            if (current.Message.Contains("Too Many Requests", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    // ── IDisposable ───────────────────────────────────────────────────────────

    public void Dispose()
    {
        _cts.Cancel();

        // Let the monitor observe cancellation before its handles are disposed,
        // otherwise it can fault on a disposed collection/semaphore mid-iteration.
        try { _monitorTask.Wait(TimeSpan.FromSeconds(5)); }
        catch (AggregateException) { /* cancellation surfaced through the task */ }

        _available.Dispose();
        _refillNeeded.Dispose();
        _routeCts.Dispose();
        _cts.Dispose();
    }
}
