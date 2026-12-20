namespace ptr727.LanguageTags.Tests;

public sealed class AtomicFileTests
{
    [Fact]
    public async Task WriteAsync_ReplacesTheTargetAndLeavesNoTempFile()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("AtomicFileTests");
        try
        {
            string path = Path.Combine(directory.FullName, "Target.json");
            await File.WriteAllTextAsync(path, "old", TestContext.Current.CancellationToken);

            await AtomicFile.WriteAsync(
                path,
                (stream, token) => stream.WriteAsync("new"u8.ToArray(), token).AsTask(),
                TestContext.Current.CancellationToken
            );

            string content = await File.ReadAllTextAsync(
                path,
                TestContext.Current.CancellationToken
            );
            _ = content.Should().Be("new");
            _ = Directory.GetFileSystemEntries(directory.FullName).Should().Equal(path);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task WriteAsync_WhenTheWriteThrows_KeepsTheOldContentAndLeavesNoTempFile()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("AtomicFileTests");
        try
        {
            string path = Path.Combine(directory.FullName, "Target.json");
            await File.WriteAllTextAsync(path, "old", TestContext.Current.CancellationToken);

            Func<Task> write = () =>
                AtomicFile.WriteAsync(
                    path,
                    async (stream, token) =>
                    {
                        await stream.WriteAsync("partial"u8.ToArray(), token).ConfigureAwait(true);
                        throw new InvalidOperationException("Write failed");
                    },
                    TestContext.Current.CancellationToken
                );

            _ = await write.Should().ThrowAsync<InvalidOperationException>();
            string content = await File.ReadAllTextAsync(
                path,
                TestContext.Current.CancellationToken
            );
            _ = content.Should().Be("old");
            _ = Directory.GetFileSystemEntries(directory.FullName).Should().Equal(path);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task WriteAsync_WhenCancelledAfterTheWrite_KeepsTheOldContent()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("AtomicFileTests");
        try
        {
            string path = Path.Combine(directory.FullName, "Target.json");
            await File.WriteAllTextAsync(path, "old", TestContext.Current.CancellationToken);
            using CancellationTokenSource stop = new();

            // The writer ignores the token and finishes, so only the check before the move can stop the replace.
            Func<Task> write = () =>
                AtomicFile.WriteAsync(
                    path,
                    async (stream, _) =>
                    {
                        await stream
                            .WriteAsync("new"u8.ToArray(), CancellationToken.None)
                            .ConfigureAwait(true);
                        await stop.CancelAsync().ConfigureAwait(true);
                    },
                    stop.Token
                );

            _ = await write.Should().ThrowAsync<OperationCanceledException>();
            string content = await File.ReadAllTextAsync(
                path,
                TestContext.Current.CancellationToken
            );
            _ = content.Should().Be("old");
            _ = Directory.GetFileSystemEntries(directory.FullName).Should().Equal(path);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task WriteAsync_WhenCancelled_KeepsTheOldContentAndLeavesNoTempFile()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("AtomicFileTests");
        try
        {
            string path = Path.Combine(directory.FullName, "Target.json");
            await File.WriteAllTextAsync(path, "old", TestContext.Current.CancellationToken);
            using CancellationTokenSource cancelled = new();
            await cancelled.CancelAsync();

            Func<Task> write = () =>
                AtomicFile.WriteAsync(
                    path,
                    (stream, token) => stream.WriteAsync("new"u8.ToArray(), token).AsTask(),
                    cancelled.Token
                );

            _ = await write.Should().ThrowAsync<OperationCanceledException>();
            string content = await File.ReadAllTextAsync(
                path,
                TestContext.Current.CancellationToken
            );
            _ = content.Should().Be("old");
            _ = Directory.GetFileSystemEntries(directory.FullName).Should().Equal(path);
        }
        finally
        {
            directory.Delete(true);
        }
    }
}
