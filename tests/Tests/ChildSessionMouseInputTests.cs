using System.IO;
using System.IO.Pipes;
using NUnit.Framework;
using XXB.Desktop.ChildSession;
using XXB.Desktop.Session;

namespace Tests;

internal sealed class ChildSessionMouseInputTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Test]
    public async Task Server_reports_creation_failure_and_recovers()
    {
        var sessionId = NewTestSessionId();
        var pipeName = ChildSessionMouseInputPipe.GetPipeName(sessionId);
        var failure = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var listening = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var blocker = ChildSessionPipeSecurity.CreateServerPipe(pipeName);
        using var server = new ChildSessionMouseInputServer(sessionId, null, (level, message) =>
        {
            if (level == LogLevel.Warning)
                failure.TrySetResult(message);
            if (level == LogLevel.Normal)
                listening.TrySetResult(message);
        });

        var warning = await failure.Task.WaitAsync(TestTimeout);
        Assert.That(warning, Does.Contain(pipeName).And.Contain("失败").And.Contain("0x"));
        Assert.That(listening.Task.IsCompleted, Is.False);
        blocker.Dispose();

        Assert.That(await listening.Task.WaitAsync(TestTimeout), Does.Contain("已创建"));
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var timeout = new CancellationTokenSource(TestTimeout);
        await client.ConnectAsync(timeout.Token);
        await client.WriteAsync(new byte[sizeof(int)], timeout.Token);
        var response = new byte[2];
        await client.ReadExactlyAsync(response, timeout.Token);
        Assert.That(response, Is.EqualTo(new byte[2]));
    }

    [TestCase(false, "连接管道超时")]
    [TestCase(true, "握手超时")]
    public async Task Client_distinguishes_connection_and_handshake_timeout(bool startPipe, string expectedStage)
    {
        var sessionId = NewTestSessionId();
        using var server = startPipe
            ? ChildSessionPipeSecurity.CreateServerPipe(ChildSessionMouseInputPipe.GetPipeName(sessionId))
            : null;
        using var timeout = new CancellationTokenSource(TestTimeout);
        var diagnostic = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new ChildSessionMouseInputClient(sessionId, Path.Combine(AppContext.BaseDirectory, "test.exe"));
        client.DiagnosticReported += message => diagnostic.TrySetResult(message);
        client.Start();

        if (server is not null)
        {
            await server.WaitForConnectionAsync(timeout.Token);
            await server.ReadExactlyAsync(new byte[sizeof(int)], timeout.Token);
        }

        Assert.That(await diagnostic.Task.WaitAsync(TestTimeout), Does.Contain(expectedStage));
        Assert.That(client.IsHandling, Is.False);
    }

    private static uint NewTestSessionId() => (uint)Random.Shared.Next() | 0x80000000u;
}
