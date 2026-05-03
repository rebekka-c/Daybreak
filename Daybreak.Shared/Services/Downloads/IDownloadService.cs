using Daybreak.Shared.Models.Async;

namespace Daybreak.Shared.Services.Downloads;

public interface IDownloadService
{
    /// <summary>
    /// Downloads a file using <see cref="DownloadOptions.Default"/>.
    /// </summary>
    Task<bool> DownloadFile(string downloadUri, string destinationPath, IProgress<ProgressUpdate> progress, CancellationToken cancellationToken);

    /// <summary>
    /// Downloads a file with caller-supplied <see cref="DownloadOptions"/> controlling
    /// header timeout, per-chunk read timeout, and retry behaviour. On any failure
    /// (HTTP error, timeout, IO exception) the destination file is removed so a
    /// partial / corrupt download is never left on disk.
    /// </summary>
    Task<bool> DownloadFile(string downloadUri, string destinationPath, IProgress<ProgressUpdate> progress, DownloadOptions options, CancellationToken cancellationToken);
}
