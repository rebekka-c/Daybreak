using Daybreak.Services.Downloads;
using Daybreak.Shared.Models.Async;
using Daybreak.Shared.Models.Metrics;
using Daybreak.Shared.Services.Downloads;
using Daybreak.Shared.Services.Metrics;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using System.Diagnostics.Metrics;
using System.Extensions.Core;
using System.Net;
using System.Text;

namespace Daybreak.Tests.Services.Downloads;

[TestClass]
public class DownloadServiceTests
{
    private static readonly DownloadOptions FastTimeouts = new()
    {
        HeaderTimeout = TimeSpan.FromMilliseconds(150),
        ChunkReadTimeout = TimeSpan.FromMilliseconds(150),
        MaxRetries = 0,
        RetryDelay = TimeSpan.FromMilliseconds(10),
    };

    private readonly IMetricsService metricsService = Substitute.For<IMetricsService>();
    private readonly IHttpClient<DownloadService> httpClient = Substitute.For<IHttpClient<DownloadService>>();
    private readonly ILogger<DownloadService> logger = Substitute.For<ILogger<DownloadService>>();
    private readonly IProgress<ProgressUpdate> progress = Substitute.For<IProgress<ProgressUpdate>>();
    private readonly string tempDir;
    private readonly string destinationPath;

    public DownloadServiceTests()
    {
        var meter = new Meter("DownloadServiceTests");
        var histogram = meter.CreateHistogram<double>("download.speed", "bytes/sec", "test");
        this.metricsService
            .CreateHistogram<double>(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<AggregationTypes>())
            .Returns(histogram);

        this.tempDir = Path.Combine(Path.GetTempPath(), "DownloadServiceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(this.tempDir);
        this.destinationPath = Path.Combine(this.tempDir, "download.bin");
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(this.tempDir, recursive: true); } catch { /* best-effort */ }
    }

    private DownloadService CreateService() => new(this.metricsService, this.httpClient, this.logger);

    private static HttpResponseMessage OkResponse(byte[] body)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Content = new ByteArrayContent(body);
        response.Content.Headers.ContentLength = body.Length;
        return response;
    }

    [TestMethod]
    public async Task DownloadFile_Success_WritesFileAndReturnsTrue()
    {
        var payload = Encoding.UTF8.GetBytes("hello daybreak");
        this.httpClient
            .GetAsync(Arg.Any<string>(), HttpCompletionOption.ResponseHeadersRead, Arg.Any<CancellationToken>())
            .Returns(OkResponse(payload));

        var service = this.CreateService();

        var result = await service.DownloadFile("https://example/test", this.destinationPath, this.progress, FastTimeouts, CancellationToken.None);

        result.Should().BeTrue();
        File.Exists(this.destinationPath).Should().BeTrue();
        (await File.ReadAllBytesAsync(this.destinationPath)).Should().BeEquivalentTo(payload);
    }

    [TestMethod]
    public async Task DownloadFile_NonSuccessStatus_ReturnsFalseAndDoesNotCreateFile()
    {
        var response = new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("missing") };
        this.httpClient
            .GetAsync(Arg.Any<string>(), HttpCompletionOption.ResponseHeadersRead, Arg.Any<CancellationToken>())
            .Returns(response);

        var service = this.CreateService();

        var result = await service.DownloadFile("https://example/missing", this.destinationPath, this.progress, FastTimeouts, CancellationToken.None);

        result.Should().BeFalse();
        File.Exists(this.destinationPath).Should().BeFalse();
    }

    [TestMethod]
    public async Task DownloadFile_HttpFailure_NotRetried_EvenWithRetriesConfigured()
    {
        var callCount = 0;
        this.httpClient
            .GetAsync(Arg.Any<string>(), HttpCompletionOption.ResponseHeadersRead, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                callCount++;
                return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("boom") };
            });

        var service = this.CreateService();
        var options = FastTimeouts with { MaxRetries = 3 };

        var result = await service.DownloadFile("https://example/boom", this.destinationPath, this.progress, options, CancellationToken.None);

        result.Should().BeFalse();
        callCount.Should().Be(1, because: "HTTP errors are deterministic and must not trigger retries");
        File.Exists(this.destinationPath).Should().BeFalse();
    }

    [TestMethod]
    public async Task DownloadFile_HeaderTimeout_FailsWithoutRetries_AndDeletesNoFile()
    {
        // GetAsync hangs forever — the per-call HeaderTimeout in FastTimeouts must cancel it.
        this.httpClient
            .GetAsync(Arg.Any<string>(), HttpCompletionOption.ResponseHeadersRead, Arg.Any<CancellationToken>())
            .Returns(async ci =>
            {
                await Task.Delay(Timeout.Infinite, ci.Arg<CancellationToken>());
                return new HttpResponseMessage(); // unreachable
            });

        var service = this.CreateService();

        var result = await service.DownloadFile("https://example/slow-headers", this.destinationPath, this.progress, FastTimeouts, CancellationToken.None);

        result.Should().BeFalse();
        File.Exists(this.destinationPath).Should().BeFalse(because: "no file is opened until headers arrive");
    }

    [TestMethod]
    public async Task DownloadFile_HeaderTimeout_RetriesUpToMax_ThenFails()
    {
        var callCount = 0;
        this.httpClient
            .GetAsync(Arg.Any<string>(), HttpCompletionOption.ResponseHeadersRead, Arg.Any<CancellationToken>())
            .Returns(async ci =>
            {
                callCount++;
                await Task.Delay(Timeout.Infinite, ci.Arg<CancellationToken>());
                return new HttpResponseMessage();
            });

        var service = this.CreateService();
        var options = FastTimeouts with { MaxRetries = 2 };

        var result = await service.DownloadFile("https://example/always-slow", this.destinationPath, this.progress, options, CancellationToken.None);

        result.Should().BeFalse();
        callCount.Should().Be(3, because: "1 + MaxRetries(=2) = 3 total attempts");
    }

    [TestMethod]
    public async Task DownloadFile_RetriesOnTransientFailure_SucceedsOnSecondAttempt()
    {
        var payload = Encoding.UTF8.GetBytes("eventual success");
        var callCount = 0;
        this.httpClient
            .GetAsync(Arg.Any<string>(), HttpCompletionOption.ResponseHeadersRead, Arg.Any<CancellationToken>())
            .Returns(async ci =>
            {
                callCount++;
                if (callCount == 1)
                {
                    await Task.Delay(Timeout.Infinite, ci.Arg<CancellationToken>()); // first attempt times out
                    return new HttpResponseMessage();
                }
                return OkResponse(payload);
            });

        var service = this.CreateService();
        var options = FastTimeouts with { MaxRetries = 2 };

        var result = await service.DownloadFile("https://example/flaky", this.destinationPath, this.progress, options, CancellationToken.None);

        result.Should().BeTrue();
        callCount.Should().Be(2);
        (await File.ReadAllBytesAsync(this.destinationPath)).Should().BeEquivalentTo(payload);
    }

    [TestMethod]
    public async Task DownloadFile_CallerCancellation_PropagatesAsOperationCancelled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel(); // already cancelled before we start

        this.httpClient
            .GetAsync(Arg.Any<string>(), HttpCompletionOption.ResponseHeadersRead, Arg.Any<CancellationToken>())
            .Returns(async ci =>
            {
                await Task.Delay(Timeout.Infinite, ci.Arg<CancellationToken>());
                return new HttpResponseMessage();
            });

        var service = this.CreateService();
        var options = FastTimeouts with { MaxRetries = 5 };

        Func<Task> act = async () =>
            await service.DownloadFile("https://example/cancelled", this.destinationPath, this.progress, options, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>(
            because: "caller cancellation must propagate and never trigger retry logic");
        File.Exists(this.destinationPath).Should().BeFalse();
    }

    [TestMethod]
    public async Task DownloadFile_BackwardCompat_DefaultOverloadStillWorks()
    {
        var payload = Encoding.UTF8.GetBytes("default");
        this.httpClient
            .GetAsync(Arg.Any<string>(), HttpCompletionOption.ResponseHeadersRead, Arg.Any<CancellationToken>())
            .Returns(OkResponse(payload));

        var service = this.CreateService();

        var result = await service.DownloadFile("https://example/default", this.destinationPath, this.progress, CancellationToken.None);

        result.Should().BeTrue();
        File.Exists(this.destinationPath).Should().BeTrue();
    }
}
