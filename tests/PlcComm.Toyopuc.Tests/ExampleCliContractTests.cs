using System.Diagnostics;
using System.Text;

namespace PlcComm.Toyopuc.Tests;

#if NET9_0
public sealed class ExampleCliContractTests
{
    private static readonly string RepoRoot = Path.GetFullPath(
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    private const string BuildConfiguration = "Debug";

    private static readonly SemaphoreSlim BuildGate = new(1, 1);
    private static readonly HashSet<string> BuiltProjects = new(StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void ReconnectSamples_ClassifyByExceptionTypeWithoutMessageMatching()
    {
        var pollingSource = File.ReadAllText(Path.Combine(
            RepoRoot,
            "examples/PlcComm.Toyopuc.PollingReconnectSample/Program.cs"));
        var policySource = File.ReadAllText(Path.Combine(
            RepoRoot,
            "examples/OperationalCommon/OperationalCommon.cs"));

        Assert.Contains("ReconnectPolicy", pollingSource, StringComparison.Ordinal);
        Assert.Contains("ToyopucTransportError", policySource, StringComparison.Ordinal);
        Assert.Contains("ToyopucTimeoutError", policySource, StringComparison.Ordinal);
        Assert.DoesNotContain("ex.Message ==", pollingSource + policySource, StringComparison.Ordinal);
        Assert.DoesNotContain("Connection closed while", pollingSource + policySource, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(
        @"examples\PlcComm.Toyopuc.HighLevelSample\PlcComm.Toyopuc.HighLevelSample.csproj",
        "Toyopuc high-level sample",
        "ReadTypedAsync")]
    [InlineData(
        @"examples\PlcComm.Toyopuc.MinimalRead\PlcComm.Toyopuc.MinimalRead.csproj",
        "Toyopuc minimal read example",
        "P1-D0000")]
    [InlineData(
        @"tools\validation\PlcComm.Toyopuc.SmokeTest\PlcComm.Toyopuc.SmokeTest.csproj",
        "Toyopuc smoke test",
        "default: P1-D0000")]
    [InlineData(
        @"tools\validation\PlcComm.Toyopuc.SoakMonitor\PlcComm.Toyopuc.SoakMonitor.csproj",
        "Toyopuc soak monitor",
        "P1-D0000,P1-M0000,U08000")]
    [InlineData(
        @"tools\validation\PlcComm.Toyopuc.WriteLimitProbe\PlcComm.Toyopuc.WriteLimitProbe.csproj",
        "Toyopuc safe write-limit confirmation",
        "required; no PLC profile is inferred")]
    [InlineData(
        @"tools\validation\PlcComm.Toyopuc.BitPatternProbe\PlcComm.Toyopuc.BitPatternProbe.csproj",
        "Toyopuc bit-to-packed readback probe",
        "required; no PLC profile is inferred")]
    public async Task ExampleCli_HelpOutput_ContainsStableUsage(
        string projectPath,
        string expectedHeader,
        string expectedContract)
    {
        var result = await RunProjectAsync(projectPath, "--help");

        Assert.Equal(0, result.ExitCode);
        Assert.Contains(expectedHeader, result.Stdout, StringComparison.Ordinal);
        Assert.Contains(expectedContract, result.Stdout, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(@"examples\PlcComm.Toyopuc.HighLevelSample\PlcComm.Toyopuc.HighLevelSample.csproj")]
    [InlineData(@"examples\PlcComm.Toyopuc.MinimalRead\PlcComm.Toyopuc.MinimalRead.csproj")]
    [InlineData(@"tools\validation\PlcComm.Toyopuc.WriteLimitProbe\PlcComm.Toyopuc.WriteLimitProbe.csproj")]
    [InlineData(@"tools\validation\PlcComm.Toyopuc.BitPatternProbe\PlcComm.Toyopuc.BitPatternProbe.csproj")]
    public async Task ProfileSpecificExamples_RejectOmittedProfile(string projectPath)
    {
        var result = await RunProjectAsync(projectPath);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("profile is required", result.AllOutput, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SmokeTest_RejectsConflictingDeviceModes()
    {
        var result = await RunProjectAsync(
            @"tools\validation\PlcComm.Toyopuc.SmokeTest\PlcComm.Toyopuc.SmokeTest.csproj",
            "--devices",
            "P1-D0000",
            "--device",
            "P1-D0001");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains(
            "--devices cannot be combined with --device, --count, --write-value, --write-pattern, or --toggle-bit-write",
            result.AllOutput,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task SmokeTest_RejectsReadOnlyProbeWithWriteArguments()
    {
        var result = await RunProjectAsync(
            @"tools\validation\PlcComm.Toyopuc.SmokeTest\PlcComm.Toyopuc.SmokeTest.csproj",
            "--probe-counts",
            "1,2",
            "--write-value",
            "0x1234");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains(
            "--probe-counts is read-only and cannot be combined with write options",
            result.AllOutput,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task SoakMonitor_RequiresDeviceList()
    {
        var result = await RunProjectAsync(
            @"tools\validation\PlcComm.Toyopuc.SoakMonitor\PlcComm.Toyopuc.SoakMonitor.csproj",
            "--profile",
            "toyopuc:pc10g:pc10");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("--devices is required", result.AllOutput, StringComparison.Ordinal);
    }

    private static async Task<CliResult> RunProjectAsync(string relativeProjectPath, params string[] appArgs)
    {
        var normalizedPath = NormalizeRelativePath(relativeProjectPath);
        await EnsureProjectBuiltAsync(normalizedPath);

        var args = new List<string>
        {
            "run",
            "--no-build",
            "--project",
            normalizedPath,
            "--",
        };
        args.AddRange(appArgs);

        return await RunDotnetAsync(args);
    }

    private static async Task EnsureProjectBuiltAsync(string relativeProjectPath)
    {
        var normalizedPath = NormalizeRelativePath(relativeProjectPath);
        if (BuiltProjects.Contains(normalizedPath))
        {
            return;
        }

        await BuildGate.WaitAsync();
        try
        {
            if (BuiltProjects.Contains(normalizedPath))
            {
                return;
            }

            var result = await RunDotnetAsync(
                "build",
                // Keep persistent build workers out of the redirected CLI test process.
                "--disable-build-servers",
                "--no-restore",
                "--nologo",
                "-v",
                "quiet",
                "-c",
                BuildConfiguration,
                normalizedPath);

            Assert.True(
                result.ExitCode == 0,
                $"Failed to build example project before CLI test.{Environment.NewLine}{result.FormatForFailure()}");

            BuiltProjects.Add(normalizedPath);
        }
        finally
        {
            BuildGate.Release();
        }
    }

    private static async Task<CliResult> RunDotnetAsync(params string[] args)
    {
        return await RunDotnetAsync((IReadOnlyList<string>)args);
    }

    private static async Task<CliResult> RunDotnetAsync(IReadOnlyList<string> args)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = RepoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        process.StartInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        process.StartInfo.Environment["DOTNET_NOLOGO"] = "1";
        process.StartInfo.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";

        foreach (var arg in args)
        {
            process.StartInfo.ArgumentList.Add(arg);
        }

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var stopwatch = Stopwatch.StartNew();

        process.OutputDataReceived += (_, eventArgs) =>
        {
            if (eventArgs.Data is not null)
            {
                stdout.AppendLine(eventArgs.Data);
            }
        };
        process.ErrorDataReceived += (_, eventArgs) =>
        {
            if (eventArgs.Data is not null)
            {
                stderr.AppendLine(eventArgs.Data);
            }
        };

        Assert.True(process.Start(), $"Failed to start dotnet for arguments: {string.Join(" ", args)}");

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            process.WaitForExit();
        }
        catch (OperationCanceledException)
        {
            var killRequested = false;
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    killRequested = true;
                }
            }
            catch (InvalidOperationException)
            {
                // The child exited between the timeout and the kill request.
            }

            // Wait for exit and redirected output callbacks, with bounded cleanup.
            var outputDrained = false;
            try
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await process.WaitForExitAsync(cleanup.Token);
                process.WaitForExit();
                outputDrained = true;
            }
            catch (OperationCanceledException)
            {
                // Cleanup timed out; avoid reading buffers while callbacks may still run.
            }

            throw new TimeoutException(
                $"Timed out after {stopwatch.Elapsed} running: dotnet {string.Join(" ", args)}" +
                Environment.NewLine + $"Kill requested: {killRequested}; output drained: {outputDrained}" +
                Environment.NewLine + "Stdout:" + Environment.NewLine +
                (outputDrained ? stdout.ToString() : "<unavailable: output not drained>") +
                Environment.NewLine + "Stderr:" + Environment.NewLine +
                (outputDrained ? stderr.ToString() : "<unavailable: output not drained>"));
        }

        return new CliResult(args.ToArray(), process.ExitCode, stdout.ToString(), stderr.ToString());
    }

    private sealed record CliResult(IReadOnlyList<string> Args, int ExitCode, string Stdout, string Stderr)
    {
        public string AllOutput => string.Concat(Stdout, Environment.NewLine, Stderr);

        public string FormatForFailure()
        {
            return string.Join(
                Environment.NewLine,
                $"Command : dotnet {string.Join(" ", Args)}",
                $"ExitCode: {ExitCode}",
                "Stdout:",
                Stdout,
                "Stderr:",
                Stderr);
        }
    }

    private static string NormalizeRelativePath(string relativePath)
    {
        var segments = relativePath
            .Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);

        return Path.Combine(segments);
    }
}
#endif
