using System.ComponentModel;
using System.Diagnostics;
using CodingAgentRunner.Execution.Hardening;
using CodingAgentRunner.Model;

namespace CodingAgentRunner.Tests.Sessions;

internal sealed record LiveTestPrerequisite(string? SkipReason = null, Exception? Failure = null)
{
    public void AssertReady()
    {
        if (Failure is not null)
            throw new InvalidOperationException("Could not check the live test prerequisites.", Failure);
        if (SkipReason is not null)
            throw new InvalidOperationException(SkipReason);
    }

    public static LiveTestPrerequisite Check(string cliName, string executable, string[] authArguments,
        string versionRequirement, Func<string?, bool>? supportsVersion = null,
        Func<string[], (int ExitCode, string Stdout)>? probe = null)
    {
        probe ??= arguments => Run(BinaryResolver.Resolve(executable), arguments);
        try
        {
            (int ExitCode, string Stdout) version;
            try
            {
                version = probe(["--version"]);
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 2 || (OperatingSystem.IsWindows() && ex.NativeErrorCode == 3))
            {
                return new(SkipReason: versionRequirement);
            }

            if (version.ExitCode != 0)
                throw new InvalidOperationException($"{cliName} version probe exited with code {version.ExitCode}.");
            if (supportsVersion is not null)
            {
                var parsed = CliModelDiscoveryProcess.ParseVersion(version.Stdout);
                if (parsed is null)
                    throw new InvalidOperationException($"{cliName} version probe did not report a version.");
                if (!supportsVersion(parsed))
                    return new(SkipReason: versionRequirement);
            }

            var auth = probe(authArguments);
            return auth.ExitCode switch
            {
                0 => new(),
                1 => new(SkipReason: $"Sign in using the {cliName} CLI to run this test."),
                _ => throw new InvalidOperationException($"{cliName} auth probe exited with code {auth.ExitCode}."),
            };
        }
        catch (Exception ex)
        {
            // Discovery must still find the tests. Surface a probe failure when a
            // live test runs, instead of treating a transient failure as a skip.
            return new(Failure: ex);
        }
    }

    private static (int ExitCode, string Stdout) Run(string executable, string[] arguments)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            process.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
            Task.WhenAll(stdout, stderr).WaitAsync(timeout.Token).GetAwaiter().GetResult();
            return (process.ExitCode, stdout.GetAwaiter().GetResult());
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                process.WaitForExit(8000);
            }
        }
    }
}
