using System.Net;
using System.Security.Cryptography;
using UniGetUI.Core.Data;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Enums;

namespace UniGetUI.PackageEngine.Managers.InstallerFeeds;

public static class FeedStaging
{
    private static readonly TimeSpan StallTimeout = TimeSpan.FromMinutes(2);

    // GitHub's release download hosts sometimes drop the TLS handshake ("received an unexpected
    // EOF or 0 bytes from the transport stream"); a fresh connection usually succeeds.
    private const int MaxDownloadAttempts = 5;

    /// <summary>Delay before the first retry; each further retry waits one more of these.</summary>
    internal static TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Test seam for the download client's handler.</summary>
    internal static Func<HttpMessageHandler>? HandlerFactory { get; set; }

    /// <summary>Copies a folder-feed package, or downloads a web-feed one, to the given path.</summary>
    public static async Task StageAsync(Uri location, long expectedSize, string destination, Action<string> log,
        Action<OperationProgress> progress, CancellationToken cancellationToken)
    {
        progress(OperationProgress.ForStage(OperationProgressStage.Downloading));
        if (location.IsFile)
        {
            log($"Copying {location.LocalPath}...");
            await using var source = File.OpenRead(location.LocalPath);
            await using var target = File.Create(destination);
            await CopyAsync(source, target, source.Length, progress, cancellationToken);
            return;
        }

        log($"Downloading {location}...");
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await DownloadAsync(location, expectedSize, destination, progress, cancellationToken);
                return;
            }
            catch (Exception ex) when (IsTransientDownloadFailure(ex, cancellationToken))
            {
                DeletePartial(destination);
                if (attempt >= MaxDownloadAttempts)
                    throw;
                log($"The download failed ({ex.Message}). Retrying ({attempt + 1} of {MaxDownloadAttempts})...");
                await Task.Delay(RetryDelay * attempt, cancellationToken);
            }
        }
    }

    private static async Task DownloadAsync(Uri location, long expectedSize, string destination,
        Action<OperationProgress> progress, CancellationToken cancellationToken)
    {
        using HttpClient client = HandlerFactory is { } handlerFactory
            ? new HttpClient(handlerFactory(), disposeHandler: true)
            : new HttpClient(CoreTools.GenericHttpClientParameters);
        client.DefaultRequestHeaders.UserAgent.ParseAdd(CoreData.UserAgentString);
        using var response = await client.GetAsync(location, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using (var body = await response.Content.ReadAsStreamAsync(cancellationToken))
        await using (var target = File.Create(destination))
            await CopyAsync(body, target, response.Content.Headers.ContentLength ?? expectedSize, progress, cancellationToken);
    }

    /// <summary>
    /// Network-level failures worth another attempt: a dropped connection or TLS handshake, a
    /// stalled stream, a timeout while the caller did not cancel, or a server-side error status.
    /// A 4xx answer (other than 408/429) means asking again will not help.
    /// </summary>
    private static bool IsTransientDownloadFailure(Exception ex, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return false;
        return ex switch
        {
            HttpRequestException http => http.StatusCode is null
                || (int)http.StatusCode >= 500
                || http.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests,
            IOException => true,
            TaskCanceledException => true,
            _ => false,
        };
    }

    private static void DeletePartial(string destination)
    {
        try
        {
            if (File.Exists(destination))
                File.Delete(destination);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static async Task CopyAsync(Stream source, Stream target, long total, Action<OperationProgress> progress,
        CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[1024 * 1024];
        long copied = 0;
        using var stalled = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        while (true)
        {
            // A source that stops sending must not hold the install, nor the helper's one install at a time.
            stalled.CancelAfter(StallTimeout);
            int read;
            try { read = await source.ReadAsync(buffer, stalled.Token); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new IOException($"The package stopped arriving for {StallTimeout.TotalSeconds} seconds.");
            }
            if (read == 0)
                break;
            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            copied += read;
            progress(OperationProgress.FromDownload((ulong)copied, (ulong)Math.Max(total, 0)));
        }
    }

    /// <summary>Refuses a staged file whose hash differs from the one the feed index announces.</summary>
    public static void VerifyHash(string? expected, string staged)
    {
        if (expected is null)
            return;
        using var stream = File.OpenRead(staged);
        string actual = Convert.ToHexStringLower(SHA256.HashData(stream));
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"The downloaded package's SHA-256 is {actual}, but the feed index announces {expected}.");
    }
}
