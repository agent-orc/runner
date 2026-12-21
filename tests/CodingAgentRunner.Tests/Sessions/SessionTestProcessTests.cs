using System.Diagnostics;

namespace CodingAgentRunner.Tests.Sessions;

public sealed class SessionTestProcessTests
{
    [Fact]
    public async Task DisposeAfterChildExitAndPeerClosureDoesNotThrow()
    {
        using var cli = new SessionTestProcess();
        var startInfo = new ProcessStartInfo { RedirectStandardInput = true };
        startInfo.ArgumentList.Add("app-server");
        var spawn = cli.Spawn(startInfo);
        using var process = spawn.Process;
        using var stdin = spawn.Stdin;
        using var stdout = spawn.Stdout;
        using var stderr = spawn.Stderr;
        using var child = await cli.Launches.Reader.ReadAsync();

        process.Kill();
        Assert.True(process.WaitForExit(5000));
        // The helper uses a separate pipe to simulate the child's protocol.
        stdin.Dispose();

        child.Dispose();
        child.Dispose();
    }

    [Fact]
    public void DisposeAttemptsRemoteCleanupEvenWhenFinalFlushFails()
    {
        var spawn = SessionTestProcess.SpawnVersion(new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        }, "0.99.0");
        using var process = spawn.Process;
        using var stdout = spawn.Stdout;
        using var stderr = spawn.Stderr;
        var remote = new BrokenPipeOnCloseStream();
        using var child = new SessionTestProcess.Child(process, remote, [], null);
        Assert.True(process.WaitForExit(5000));
        remote.BreakPipe = true;

        child.Dispose();
        child.Dispose();

        Assert.True(remote.FlushFailed);
        Assert.Equal(1, remote.DisposeAttempts);
    }

    private sealed class BrokenPipeOnCloseStream : MemoryStream
    {
        public bool BreakPipe { get; set; }
        public bool FlushFailed { get; private set; }
        public int DisposeAttempts { get; private set; }

        public override void Flush()
        {
            if (BreakPipe)
            {
                FlushFailed = true;
                throw new IOException("Pipe is broken.");
            }
            base.Flush();
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                DisposeAttempts++;
                throw new IOException("Pipe is broken.");
            }
        }
    }
}
