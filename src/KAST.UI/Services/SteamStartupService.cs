using KAST.Core.Interfaces;
using KAST.Infrastructure.Steam;

namespace KAST.UI.Services;

public sealed class SteamStartupService(
    IServiceProvider services,
    ILogger<SteamStartupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var steam = services.GetRequiredService<ISteamService>();
        await RestoreDownloadServerAsync(steam, stoppingToken);
        try
        {
            var cache = SteamClientService.PeekTokenCache();
            if (cache is { } c)
            {
                logger.LogInformation("Restoring Steam session for {Username}", c.Username);
                var ok = await steam.LoginWithTokenAsync(c.Username, c.RefreshToken, stoppingToken);
                if (ok)
                {
                    logger.LogInformation("Steam session restored: {Username}", c.Username);
                    return;
                }

                logger.LogWarning("Cached Steam token invalid; falling back to anonymous");
            }

            var anon = await steam.LoginAnonymousAsync(stoppingToken);
            logger.LogInformation("Steam connected: {Result}", anon ? "anonymous" : "failed");
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Steam startup connection failed");
        }
    }

    /// <summary>Re-applies the admin's pinned download server before any download can start.</summary>
    private async Task RestoreDownloadServerAsync(ISteamService steam, CancellationToken ct)
    {
        try
        {
            using var scope = services.CreateScope();
            var settings = await scope.ServiceProvider.GetRequiredService<ISettingsService>().GetSettingsAsync(ct);
            if (settings.CdnServerHost is { Length: > 0 } host)
            {
                steam.SetPreferredCdnServer(host);
                logger.LogInformation("Steam downloads pinned to {Host}", host);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            // A bad stored value must not block Steam login: fall back to automatic
            logger.LogWarning(ex, "Could not restore the download server setting; using automatic selection");
        }
    }
}
