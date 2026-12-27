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

    // An abort dumps core by default, and the test has no use for one.
    private const string RunAppWithoutCoreDump = "ulimit -c 0\n" + RunApp;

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

        using CancellationTokenSource timeout = CreateTimeout();
        await using StalledApp app = await StalledApp.StartAsync(RunApp, timeout.Token);

        await app.SignalAsync(signalName, timeout.Token);
        (string text, string error) = await app.WaitForExitAsync(timeout.Token);

        _ = text.Should().Contain($"STATUS signal={signalNumber} exit=0");
        _ = text.Should().Contain("SIG" + signalName + " received");
        _ = error.Should().NotContain("Unhandled exception");
        app.AssertNothingLeftBehind();
    }

    [Fact]
    public async Task Create_SignalDuringAnAbort_StillDiesByTheAbort()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Skip("The signal test needs env, perl and POSIX signals.");
            return;
        }

        DirectoryInfo triggerDirectory = Directory.CreateTempSubdirectory("SignalTests");
        try
        {
            string trigger = Path.Combine(triggerDirectory.FullName, "throw");
            using CancellationTokenSource timeout = CreateTimeout();
            await using StalledApp app = await StalledApp.StartAsync(
                RunAppWithoutCoreDump,
                timeout.Token,
                new()
                {
                    ["DOTNET_STARTUP_HOOKS"] = typeof(StartupHook).Assembly.Location,
                    [StartupHook.TriggerVariable] = trigger,
                }
            );

            await File.WriteAllTextAsync(trigger, string.Empty, timeout.Token);
            await app.WaitForAbortAsync(timeout.Token);
            // The stop ends the main path while the hook holds the abort open.
            await app.SignalAsync("INT", timeout.Token);
            (string text, string error) = await app.WaitForExitAsync(timeout.Token);

            _ = text.Should().Contain("STATUS signal=6 exit=0");
            _ = error.Should().Contain("Unhandled exception").And.Contain(StartupHook.Message);
            app.AssertNothingLeftBehind();
        }
        finally
        {
            triggerDirectory.Delete(true);
        }
    }

    private static CancellationTokenSource CreateTimeout()
    {
        CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken
        );
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        return timeout;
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

    // The app as a child, stalled on its first download.
    private sealed class StalledApp : IAsyncDisposable
    {
        private readonly DirectoryInfo _solutionDirectory = Directory.CreateTempSubdirectory(
            "SignalTests"
        );
        private readonly DirectoryInfo _stateDirectory = Directory.CreateTempSubdirectory(
            "SignalTests"
        );
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly List<TcpClient> _clients = [];
        private readonly StringBuilder _output = new();
        private readonly TaskCompletionSource _aborting = new(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        private Task _accepting = Task.CompletedTask;
        private Task<string> _error = Task.FromResult(string.Empty);
        private Process? _runner;

        private string DataDirectory => Path.Combine(_solutionDirectory.FullName, "LanguageData");

        private string CodeDirectory => Path.Combine(_solutionDirectory.FullName, "LanguageTags");

        private string PidPath => Path.Combine(_stateDirectory.FullName, "app.pid");

        public static async Task<StalledApp> StartAsync(
            string shellScript,
            CancellationToken cancellationToken,
            Dictionary<string, string>? environment = null
        )
        {
            StalledApp app = new();
            try
            {
                await app.RunUntilStalledAsync(shellScript, environment, cancellationToken)
                    .ConfigureAwait(false);
                return app;
            }
            catch
            {
                await app.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        public async Task SignalAsync(string signalName, CancellationToken cancellationToken) =>
            await RunAsync(
                    "kill",
                    [
                        "-s",
                        signalName,
                        (
                            await ReadPidAsync(PidPath, cancellationToken).ConfigureAwait(false)
                        ).ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ],
                    cancellationToken
                )
                .ConfigureAwait(false);

        public async Task WaitForAbortAsync(CancellationToken cancellationToken)
        {
            Task first = await Task.WhenAny(_aborting.Task, _error)
                .WaitAsync(cancellationToken)
                .ConfigureAwait(false);
            _ = first
                .Should()
                .BeSameAs(_aborting.Task, "the app ended before it reported the exception");
        }

        public async Task<(string Output, string Error)> WaitForExitAsync(
            CancellationToken cancellationToken
        )
        {
            Process runner = _runner!;
            _ = _output.Append(
                await runner.StandardOutput.ReadToEndAsync(cancellationToken).ConfigureAwait(false)
            );
            await runner.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return (
                AnsiRegex().Replace(_output.ToString(), string.Empty),
                await _error.ConfigureAwait(false)
            );
        }

        public void AssertNothingLeftBehind()
        {
            _ = Directory.GetFileSystemEntries(DataDirectory).Should().BeEmpty();
            _ = Directory.GetFileSystemEntries(CodeDirectory).Should().BeEmpty();
        }

        public async ValueTask DisposeAsync()
        {
            if (_runner is not null)
            {
                if (!_runner.HasExited)
                {
                    _runner.Kill(true);
                }
                _runner.Dispose();
            }
            _listener.Dispose();
            await _accepting.ConfigureAwait(false);
            foreach (TcpClient client in _clients)
            {
                client.Dispose();
            }
            _solutionDirectory.Delete(true);
            _stateDirectory.Delete(true);
        }

        private async Task RunUntilStalledAsync(
            string shellScript,
            Dictionary<string, string>? environment,
            CancellationToken cancellationToken
        )
        {
            _ = Directory.CreateDirectory(DataDirectory);
            _ = Directory.CreateDirectory(CodeDirectory);

            // A proxy that accepts and never answers stalls the download without any real network access.
            _listener.Start();
            _accepting = AcceptAsync(_listener, _clients, cancellationToken);
            string proxy = FormattableString.Invariant(
                $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}"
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
            startInfo.ArgumentList.Add(shellScript);
            startInfo.ArgumentList.Add(PidPath);
            startInfo.ArgumentList.Add(
                Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet"
            );
            startInfo.ArgumentList.Add(
                Path.Combine(AppContext.BaseDirectory, "LanguageTagsCreate.dll")
            );
            startInfo.ArgumentList.Add("--codepath");
            startInfo.ArgumentList.Add(_solutionDirectory.FullName);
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

            foreach ((string name, string value) in environment ?? [])
            {
                startInfo.Environment[name] = value;
            }

            _runner = Process.Start(startInfo);
            _ = _runner.Should().NotBeNull();
            _error = ReadErrorAsync(_runner.StandardError, cancellationToken);

            while (!_output.ToString().Contains(StartMarker, StringComparison.Ordinal))
            {
                string? line = await _runner
                    .StandardOutput.ReadLineAsync(cancellationToken)
                    .ConfigureAwait(false);
                _ = line.Should().NotBeNull("the app ended before it started its first download");
                _ = _output.AppendLine(line);
            }
        }

        private async Task<string> ReadErrorAsync(
            StreamReader reader,
            CancellationToken cancellationToken
        )
        {
            StringBuilder error = new();
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                _ = error.AppendLine(line);
                if (line.Contains("Unhandled exception", StringComparison.Ordinal))
                {
                    _ = _aborting.TrySetResult();
                }
            }
            return error.ToString();
        }
    }
}
