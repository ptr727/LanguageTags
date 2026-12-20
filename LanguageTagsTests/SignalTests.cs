using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace ptr727.LanguageTags.Tests;

public sealed partial class SignalTests
{
    // The per-file line is logged right before the request that the stalled proxy never answers.
    private const string StartMarker = "Downloading \"";

    // The reporter runs the app as a child so the test sees how it died rather than an exit code.
    private const string RunAndReport = """
        system(@ARGV);
        my $status = $?;
        print "STATUS signal=" . ($status & 127) . " exit=" . ($status >> 8) . "\n";
        """;

    // A shell started by a signal-ignoring parent would pass the ignored disposition on, so restore the defaults before exec.
    private const string RunApp = """
        echo $$ >"$0"
        exec env --default-signal=INT,QUIT "$@"
        """;

    [Theory]
    [InlineData("INT", 2)]
    [InlineData("TERM", 15)]
    public async Task Create_DiesBySignalAndLeavesNothingBehind(string signalName, int signalNumber)
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Skip("The signal test needs env, perl and POSIX signals.");
            return;
        }

        DirectoryInfo solutionDirectory = Directory.CreateTempSubdirectory("SignalTests");
        DirectoryInfo stateDirectory = Directory.CreateTempSubdirectory("SignalTests");
        string dataDirectory = Path.Combine(solutionDirectory.FullName, "LanguageData");
        string codeDirectory = Path.Combine(solutionDirectory.FullName, "LanguageTags");
        _ = Directory.CreateDirectory(dataDirectory);
        _ = Directory.CreateDirectory(codeDirectory);
        string pidPath = Path.Combine(stateDirectory.FullName, "app.pid");

        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        CancellationToken cancellationToken = timeout.Token;

        // A proxy that accepts and never answers stalls the download without any real network access.
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        List<TcpClient> clients = [];
        Task accepting = AcceptAsync(listener, clients, cancellationToken);
        Process? runner = null;
        try
        {
            string proxy = FormattableString.Invariant(
                $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}"
            );
            ProcessStartInfo startInfo = new("timeout")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                StandardOutputEncoding = Encoding.UTF8,
            };
            startInfo.ArgumentList.Add("120");
            startInfo.ArgumentList.Add("perl");
            startInfo.ArgumentList.Add("-e");
            startInfo.ArgumentList.Add(RunAndReport);
            startInfo.ArgumentList.Add("sh");
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(RunApp);
            startInfo.ArgumentList.Add(pidPath);
            startInfo.ArgumentList.Add(
                Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet"
            );
            startInfo.ArgumentList.Add(
                Path.Combine(AppContext.BaseDirectory, "LanguageTagsCreate.dll")
            );
            startInfo.ArgumentList.Add("--codepath");
            startInfo.ArgumentList.Add(solutionDirectory.FullName);
            foreach (
                string name in new[] { "HTTPS_PROXY", "HTTP_PROXY", "https_proxy", "http_proxy" }
            )
            {
                startInfo.Environment[name] = proxy;
            }
            foreach (string name in new[] { "NO_PROXY", "no_proxy", "ALL_PROXY", "all_proxy" })
            {
                _ = startInfo.Environment.Remove(name);
            }

            runner = Process.Start(startInfo);
            _ = runner.Should().NotBeNull();
            Task<string> error = runner.StandardError.ReadToEndAsync(cancellationToken);

            StringBuilder output = new();
            while (!output.ToString().Contains(StartMarker, StringComparison.Ordinal))
            {
                string? line = await runner.StandardOutput.ReadLineAsync(cancellationToken);
                _ = line.Should().NotBeNull("the app ended before it started its first download");
                _ = output.AppendLine(line);
            }

            await RunAsync(
                "kill",
                [
                    "-s",
                    signalName,
                    (await ReadPidAsync(pidPath, cancellationToken)).ToString(
                        System.Globalization.CultureInfo.InvariantCulture
                    ),
                ],
                cancellationToken
            );
            _ = output.Append(await runner.StandardOutput.ReadToEndAsync(cancellationToken));
            await runner.WaitForExitAsync(cancellationToken);

            string text = AnsiRegex().Replace(output.ToString(), string.Empty);
            _ = text.Should().Contain($"STATUS signal={signalNumber} exit=0");
            _ = text.Should().Contain("SIG" + signalName + " received");
            _ = (await error.ConfigureAwait(true)).Should().NotContain("Unhandled exception");
            _ = Directory.GetFileSystemEntries(dataDirectory).Should().BeEmpty();
            _ = Directory.GetFileSystemEntries(codeDirectory).Should().BeEmpty();
        }
        finally
        {
            if (runner is not null)
            {
                if (!runner.HasExited)
                {
                    runner.Kill(true);
                }
                runner.Dispose();
            }
            listener.Stop();
            await accepting.ConfigureAwait(true);
            foreach (TcpClient client in clients)
            {
                client.Dispose();
            }
            solutionDirectory.Delete(true);
            stateDirectory.Delete(true);
        }
    }

    [GeneratedRegex("\u001b\\[[0-9;]*m")]
    private static partial Regex AnsiRegex();

    private static async Task AcceptAsync(
        TcpListener listener,
        List<TcpClient> clients,
        CancellationToken cancellationToken
    )
    {
        try
        {
            while (true)
            {
                clients.Add(
                    await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false)
                );
            }
        }
        catch (Exception exception)
            when (exception
                    is OperationCanceledException
                        or SocketException
                        or ObjectDisposedException
            )
        {
            return;
        }
    }

    private static async Task<int> ReadPidAsync(string pidPath, CancellationToken cancellationToken)
    {
        string text = await File.ReadAllTextAsync(pidPath, cancellationToken).ConfigureAwait(false);
        return int.Parse(text.Trim(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task RunAsync(
        string fileName,
        string[] arguments,
        CancellationToken cancellationToken
    )
    {
        ProcessStartInfo startInfo = new(fileName) { UseShellExecute = false };
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }
        using Process? process = Process.Start(startInfo);
        _ = process.Should().NotBeNull();
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        _ = process.ExitCode.Should().Be(0);
    }
}
