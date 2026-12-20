namespace ptr727.LanguageTags;

/// <summary>
/// Writes a file so an interrupted run never leaves a partial target behind.
/// </summary>
internal static class AtomicFile
{
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Usage",
        "CA1849:Call async methods when in an async method",
        Justification = "Only the synchronous Flush(true) syncs the content to disk before the rename."
    )]
    internal static async Task WriteAsync(
        string path,
        Func<Stream, CancellationToken, Task> write,
        CancellationToken cancellationToken
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(write);

        // The temp file sits beside the target so the final move stays on one volume and is atomic.
        string tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            FileStream stream = new(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan
            );
            await using (stream.ConfigureAwait(false))
            {
                await write(stream, cancellationToken).ConfigureAwait(false);
                stream.Flush(true);
            }

            // A stop that arrived while writing must not replace the target.
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            File.Delete(tempPath);
        }
    }
}
