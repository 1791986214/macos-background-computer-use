using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Wbcu.Windows.Worker;
using Xunit;

namespace Wbcu.Tests;

public sealed class WorkerPipeTests
{
    [Fact]
    public async Task ReaderPreservesFollowingFramesAndRejectsPartialEof()
    {
        using var source = new MemoryStream(Encoding.UTF8.GetBytes("{\"n\":1}\n{\"n\":2}\r\n{\"n\":3}"));
        var reader = new WorkerPipe.Reader(source);
        using var first = await reader.ReadAsync(default);
        using var second = await reader.ReadAsync(default);
        Assert.Equal(1, first!.RootElement.GetProperty("n").GetInt32());
        Assert.Equal(2, second!.RootElement.GetProperty("n").GetInt32());
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadAsync(default).AsTask());
    }

    [Fact]
    public async Task FrameLimitsApplyToBothDirections()
    {
        using var source = new MemoryStream(new byte[WorkerPipe.MaxFrameBytes + 1]);
        var reader = new WorkerPipe.Reader(source);
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadAsync(default).AsTask());

        using var destination = new MemoryStream();
        var oversized = new { value = new string('x', WorkerPipe.MaxFrameBytes) };
        await Assert.ThrowsAsync<InvalidDataException>(() => WorkerPipe.WriteAsync(destination, oversized, default).AsTask());
        Assert.Equal(0, destination.Length);
    }

    [Fact]
    public async Task ReadAndWriteShareADeadline()
    {
        using var stream = new BlockedWriteStream();
        var reader = new WorkerPipe.Reader(stream);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            WorkerPipe.ExchangeAsync(stream, reader, new { op = "ping" }, 60));
        Assert.Equal(0, stream.Reads);
    }

    [Fact]
    public async Task RealPipeCanReuseConnectionAndRecordsPostConnectTimeout()
    {
        var name = "wbcu-test-" + Guid.NewGuid().ToString("N");
        using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var serverRun = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync(lifetime.Token);
            var reader = new WorkerPipe.Reader(server);
            for (var i = 0; i < 100; i++)
            {
                using var request = await reader.ReadAsync(lifetime.Token);
                Assert.Equal(i, request!.RootElement.GetProperty("n").GetInt32());
                await WorkerPipe.WriteAsync(server, new { ok = true, n = i }, lifetime.Token);
            }

            server.Disconnect();
            await server.WaitForConnectionAsync(lifetime.Token);
            reader = new WorkerPipe.Reader(server);
            using var ignored = await reader.ReadAsync(lifetime.Token);
            Assert.NotNull(ignored);
            // A client that expires must close the connection even when no reply comes.
            Assert.Null(await reader.ReadAsync(lifetime.Token));
        }, lifetime.Token);

        using (var client = WorkerPipe.Client(name))
        {
            await client.ConnectAsync(1000, lifetime.Token);
            var reader = new WorkerPipe.Reader(client);
            for (var i = 0; i < 100; i++)
            {
                using var reply = await WorkerPipe.ExchangeAsync(client, reader, new { n = i }, 1000);
                Assert.Equal(i, reply!.RootElement.GetProperty("n").GetInt32());
            }
        }

        var elapsed = Stopwatch.StartNew();
        var timeout = await WorkerPipe.RequestAsync(name, new { op = "ping" }, 1000, 120);
        Assert.True(timeout.Connected);
        Assert.Null(timeout.Reply);
        Assert.InRange(elapsed.ElapsedMilliseconds, 60, 1800);
        await serverRun.WaitAsync(lifetime.Token);
    }

    private sealed class BlockedWriteStream : MemoryStream
    {
        public int Reads { get; private set; }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reads++;
            return base.ReadAsync(buffer, cancellationToken);
        }
    }
}
