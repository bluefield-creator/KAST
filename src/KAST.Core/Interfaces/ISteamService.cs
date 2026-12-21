using KAST.Core.Models;

namespace KAST.Core.Interfaces;

public interface ISteamService
{
    // ── Auth ──
    Task<bool> LoginAnonymousAsync(CancellationToken ct = default);
    Task<bool> LoginWithTokenAsync(string username, string refreshToken, CancellationToken ct = default);
    Task<SteamQrAuthSession> BeginQrLoginAsync(CancellationToken ct = default);
    Task<bool> PollQrLoginAsync(SteamQrAuthSession session, CancellationToken ct = default);
    Task<SteamCredentialAuthSession> BeginCredentialLoginAsync(string username, string password, CancellationToken ct = default);
    Task<bool> SubmitCredentialGuardCodeAsync(SteamCredentialAuthSession session, string code, CancellationToken ct = default);
    Task<bool> PollCredentialLoginAsync(SteamCredentialAuthSession session, CancellationToken ct = default);
    Task LogoutAsync();

    // ── State ──
    bool IsAuthenticated { get; }          // true = logged in with a real account
    bool IsConnected { get; }              // true = connected (anonymous or real)
    string? CurrentUsername { get; }       // Steam account name (null when anonymous)
    SteamUserProfile? Profile { get; }     // persona info once SteamFriends responds
    event Action? AuthStateChanged;

    // ── Steam operations ──
    Task<ulong> DownloadWorkshopItemAsync(long workshopId, string destinationPath, IProgress<double>? progress = null, IProgress<DownloadFileProgress>? fileProgress = null, IProgress<string>? statusProgress = null, int maxParallelDownloads = 4, CancellationToken ct = default);
    Task DownloadAppAsync(uint appId, string destinationPath, IProgress<double>? progress = null, IProgress<string>? logProgress = null, bool ignorePlatformFilter = false, string branch = "public", uint[]? depotFilter = null, int maxParallelDownloads = 4, CancellationToken ct = default);
    Task<WorkshopItemInfo?> GetWorkshopItemInfoAsync(long workshopId, CancellationToken ct = default);

    /// <summary>
    /// Downloads a sample of chunks from the Arma 3 DS depot at varying parallelism levels
    /// and returns throughput measurements so the user can pick the optimal setting.
    /// </summary>
    Task<IReadOnlyList<BenchmarkResult>> BenchmarkDownloadAsync(IProgress<string>? log = null, CancellationToken ct = default);

    // ── Download server selection ──

    /// <summary>The CDN host all Steam downloads are pinned to, or <c>null</c> for Steam's automatic choice.</summary>
    string? PreferredCdnHost { get; }

    /// <summary>
    /// Lists the Steam CDN servers Steam offers this host, least loaded first.
    /// Requires a Steam connection.
    /// </summary>
    Task<IReadOnlyList<CdnServerInfo>> GetCdnServersAsync(CancellationToken ct = default);

    /// <summary>
    /// Pins every Steam download to <paramref name="host"/>, or returns to automatic
    /// selection when it is <c>null</c> or empty. Takes effect immediately: requests
    /// in flight on the previous server are abandoned and retried on the new one,
    /// and data already written is kept.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="host"/> is not a valid host name.</exception>
    void SetPreferredCdnServer(string? host);
}

/// <summary>A Steam content (CDN) server as offered by Steam's content server directory.</summary>
public class CdnServerInfo
{
    public string Host { get; init; } = string.Empty;
    /// <summary><c>CDN</c> for Valve servers, <c>SteamCache</c> for ISP caches.</summary>
    public string Type { get; init; } = string.Empty;
    public uint CellId { get; init; }
    /// <summary>Current load reported by Steam (0–100).</summary>
    public int Load { get; init; }
    public float WeightedLoad { get; init; }
}

public class SteamUserProfile
{
    public ulong SteamId { get; set; }
    public string PersonaName { get; set; } = string.Empty;
    public string? AvatarUrl { get; set; }
}

public class SteamQrAuthSession
{
    public string ChallengeUrl { get; set; } = string.Empty;
    public string? ErrorMessage { get; set; }
    public Action<string>? ChallengeUrlChanged { get; set; }
}

public class SteamCredentialAuthSession
{
    public string? ErrorMessage { get; set; }
    public bool RequiresGuardCode { get; set; }
    public string? GuardCodePrompt { get; set; }
    public bool WaitingForDeviceConfirmation { get; set; }
    public Action? StateChanged { get; set; }
}

public class WorkshopItemInfo
{
    public long WorkshopId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? ThumbnailUrl { get; set; }
    public string? Author { get; set; }
    public long SizeBytes { get; set; }
    public DateTime LastUpdated { get; set; }
    public int Subscriptions { get; set; }
    public uint ConsumerAppId { get; set; }
    public ulong ManifestId { get; set; }
    public List<string> Tags { get; set; } = [];
}

public class BenchmarkResult
{
    public int Parallelism { get; set; }
    public double MbPerSecond { get; set; }
    public long BytesDownloaded { get; set; }
    public double ElapsedSeconds { get; set; }
}
