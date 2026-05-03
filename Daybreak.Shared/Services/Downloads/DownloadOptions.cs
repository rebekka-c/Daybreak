namespace Daybreak.Shared.Services.Downloads;

/// <summary>
/// Per-call download configuration. All callers may pass their own instance to tune
/// timeout and retry behaviour without affecting other consumers of <see cref="IDownloadService"/>.
/// </summary>
public sealed record DownloadOptions
{
    /// <summary>
    /// Maximum time to wait for the HTTP response headers (the call to <c>GetAsync</c> with
    /// <c>HttpCompletionOption.ResponseHeadersRead</c>). When this elapses the request is
    /// cancelled and the attempt is treated as a failure (retried if retries remain).
    /// Default: 30 seconds.
    /// </summary>
    public TimeSpan HeaderTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Maximum time to wait for a single chunk read from the response stream. When this
    /// elapses the read is cancelled and the attempt is treated as a failure (retried if
    /// retries remain). Default: 30 seconds.
    /// </summary>
    public TimeSpan ChunkReadTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Maximum number of retry attempts after a failed download. The total number of
    /// attempts is <c>1 + MaxRetries</c>. Default: 0 (no retries — single attempt).
    /// </summary>
    public int MaxRetries { get; init; } = 0;

    /// <summary>
    /// Delay between retry attempts. Default: 2 seconds.
    /// </summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Shared singleton instance with the default values. Use this when no per-call tuning
    /// is required to avoid an allocation.
    /// </summary>
    public static DownloadOptions Default { get; } = new();
}
