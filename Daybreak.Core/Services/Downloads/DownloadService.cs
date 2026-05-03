using Daybreak.Shared.Models.Async;
using Daybreak.Shared.Models.Metrics;
using Daybreak.Shared.Services.Downloads;
using Daybreak.Shared.Services.Metrics;
using Microsoft.Extensions.Logging;
using System.Core.Extensions;
using System.Diagnostics.Metrics;
using System.Extensions.Core;

namespace Daybreak.Services.Downloads;

internal sealed class DownloadService(
    IMetricsService metricsService,
    IHttpClient<DownloadService> httpClient,
    ILogger<DownloadService> logger) : IDownloadService
{
    private const double StatusUpdateInterval = 50;
    private const int BufferSize = 1024;
    private const string MetricName = "download.speed";
    private const string MetricUnits = "bytes/sec";
    private const string MetricDescription = "Average download speed. Specified in bytes per second";

    private readonly static ProgressUpdate ProgressInitialize = new(0, "Initializing download");
    private readonly static ProgressUpdate ProgressFailed = new(1, "Download failed");
    private readonly static ProgressUpdate ProgressCompleted = new(1, "Download finished");
    private static ProgressUpdate ProgressDownload(double progress) => new(progress, "Downloading");
    private static ProgressUpdate ProgressRetry(int attempt, int maxAttempts) => new(0, $"Retrying download ({attempt}/{maxAttempts})");

    private readonly Histogram<double> averageDownloadSpeed = metricsService.ThrowIfNull().CreateHistogram<double>(MetricName, MetricUnits, MetricDescription, AggregationTypes.NoAggregate);
    private readonly IHttpClient<DownloadService> httpClient = httpClient.ThrowIfNull();
    private readonly ILogger<DownloadService> logger = logger.ThrowIfNull();

    public Task<bool> DownloadFile(string downloadUri, string destinationPath, IProgress<ProgressUpdate> progress, CancellationToken cancellationToken) =>
        this.DownloadFile(downloadUri, destinationPath, progress, DownloadOptions.Default, cancellationToken);

    public async Task<bool> DownloadFile(string downloadUri, string destinationPath, IProgress<ProgressUpdate> progress, DownloadOptions options, CancellationToken cancellationToken)
    {
        var scopedLogger = this.logger.CreateScopedLogger();
        var maxAttempts = 1 + Math.Max(0, options.MaxRetries);

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (attempt > 1)
            {
                progress.Report(ProgressRetry(attempt, maxAttempts));
                scopedLogger.LogInformation("Retrying download. Attempt {Attempt}/{MaxAttempts}", attempt, maxAttempts);
                try
                {
                    await Task.Delay(options.RetryDelay, cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
            }

            var attemptResult = await this.TryDownloadOnce(downloadUri, destinationPath, progress, options, scopedLogger, cancellationToken);

            if (attemptResult is AttemptOutcome.Success)
            {
                progress.Report(ProgressCompleted);
                return true;
            }

            if (attemptResult is AttemptOutcome.HttpFailure)
            {
                // Non-success status code — retrying won't change the response, fail fast.
                progress.Report(ProgressFailed);
                return false;
            }

            // Transient failure (timeout, IO, network). Loop to retry if we have attempts left.
        }

        scopedLogger.LogError("Download failed after {MaxAttempts} attempt(s)", maxAttempts);
        progress.Report(ProgressFailed);
        return false;
    }

    private async Task<AttemptOutcome> TryDownloadOnce(
        string downloadUri,
        string destinationPath,
        IProgress<ProgressUpdate> progress,
        DownloadOptions options,
        ScopedLogger<DownloadService> scopedLogger,
        CancellationToken cancellationToken)
    {
        progress.Report(ProgressInitialize);

        HttpResponseMessage? response = null;
        try
        {
            using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            headerCts.CancelAfter(options.HeaderTimeout);
            try
            {
                response = await this.httpClient.GetAsync(downloadUri, HttpCompletionOption.ResponseHeadersRead, headerCts.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                scopedLogger.LogWarning("Header retrieval timed out after {Timeout}", options.HeaderTimeout);
                return AttemptOutcome.TransientFailure;
            }

            if (response.IsSuccessStatusCode is false)
            {
                var details = await this.SafeReadResponseBody(response, cancellationToken);
                scopedLogger.LogError("Failed to download. Status: {StatusCode}. Details: {Details}", response.StatusCode, details);
                return AttemptOutcome.HttpFailure;
            }

            return await this.StreamToDisk(response, destinationPath, progress, options, scopedLogger, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            this.SafeDelete(destinationPath, scopedLogger);
            throw;
        }
        catch (Exception ex)
        {
            scopedLogger.LogError(ex, "Unhandled exception during download");
            this.SafeDelete(destinationPath, scopedLogger);
            return AttemptOutcome.TransientFailure;
        }
        finally
        {
            response?.Dispose();
        }
    }

    private async Task<AttemptOutcome> StreamToDisk(
        HttpResponseMessage response,
        string destinationPath,
        IProgress<ProgressUpdate> progress,
        DownloadOptions options,
        ScopedLogger<DownloadService> scopedLogger,
        CancellationToken cancellationToken)
    {
        var fileInfo = new FileInfo(destinationPath);
        fileInfo.Directory?.Create();

        using var downloadStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var fileStream = File.Open(destinationPath, FileMode.Create, FileAccess.Write);

        var downloadSize = response.Content?.Headers?.ContentLength ?? double.MaxValue;
        var buffer = new byte[BufferSize];
        var downloaded = 0d;
        var downloadedPerTimeframe = 0d;
        var tickTime = DateTime.Now;

        while (downloadStream.CanRead)
        {
            int length;
            using (var chunkCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                chunkCts.CancelAfter(options.ChunkReadTimeout);
                try
                {
                    length = await downloadStream.ReadAsync(buffer, chunkCts.Token);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    fileStream.Close();
                    this.SafeDelete(destinationPath, scopedLogger);
                    throw;
                }
                catch (OperationCanceledException)
                {
                    scopedLogger.LogWarning("Chunk read timed out after {Timeout} (downloaded {Downloaded} bytes so far)", options.ChunkReadTimeout, (long)downloaded);
                    fileStream.Close();
                    this.SafeDelete(destinationPath, scopedLogger);
                    return AttemptOutcome.TransientFailure;
                }
            }

            if (length <= 0)
            {
                break;
            }

            downloaded += length;
            downloadedPerTimeframe += length;
            await fileStream.WriteAsync(buffer.AsMemory(0, length), cancellationToken);

            if ((DateTime.Now - tickTime).TotalMilliseconds > StatusUpdateInterval)
            {
                tickTime = DateTime.Now;
                var downloadedInSecond = downloadedPerTimeframe * 1000d / StatusUpdateInterval;
                this.averageDownloadSpeed.Record(downloadedInSecond);
                downloadedPerTimeframe = 0d;
                progress.Report(ProgressDownload(downloaded / downloadSize));
            }
        }

        if (downloadSize != double.MaxValue && downloaded < downloadSize)
        {
            scopedLogger.LogError("Download incomplete. Expected {ExpectedSize} bytes but received {ActualSize} bytes", (long)downloadSize, (long)downloaded);
            fileStream.Close();
            this.SafeDelete(destinationPath, scopedLogger);
            return AttemptOutcome.TransientFailure;
        }

        scopedLogger.LogDebug("Downloaded file");
        return AttemptOutcome.Success;
    }

    private void SafeDelete(string path, ScopedLogger<DownloadService> scopedLogger)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            scopedLogger.LogWarning(ex, "Failed to delete partial download at {Path}", path);
        }
    }

    private async Task<string> SafeReadResponseBody(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch
        {
            return "<unavailable>";
        }
    }

    private enum AttemptOutcome
    {
        Success,
        HttpFailure,        // non-success status code; will not be retried
        TransientFailure,   // timeout, IO, network — eligible for retry
    }
}
