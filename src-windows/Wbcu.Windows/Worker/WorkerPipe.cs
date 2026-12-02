using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace Wbcu.Windows.Worker;

// Shared by the engine and wbcuf without loading the Windows engine into wbcuf.
internal static class WorkerPipe
{
    internal const int MaxFrameBytes = 64 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static string Name { get; } = ResolveName();

    internal static bool IsValidName(string name) => name is { Length: > 0 and <= 100 }
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static string ResolveName()
    {
        var testPipe = Environment.GetEnvironmentVariable("WBCU_WORKER_PIPE");
        if (!string.IsNullOrEmpty(testPipe) && IsValidName(testPipe)) return testPipe;

        using var process = Process.GetCurrentProcess();
        var user = Environment.UserName;
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            user = identity.User?.Value ?? user;
        }
        var suffix = Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(user)))[..16];
        return $"wbcu-worker-v2-{suffix}-{(OperatingSystem.IsWindows() ? process.SessionId : 0)}";
    }

    internal static NamedPipeClientStream Client(string name) =>
        new(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    internal sealed class Reader(Stream stream)
    {
        private readonly byte[] _buffer = new byte[4096];
        private int _start;
        private int _end;

        internal async ValueTask<JsonDocument?> ReadAsync(CancellationToken ct)
        {
            using var message = new MemoryStream();
            while (true)
            {
                if (_start == _end)
                {
                    _start = 0;
                    _end = await stream.ReadAsync(_buffer.AsMemory(), ct).ConfigureAwait(false);
                    if (_end == 0)
                    {
                        if (message.Length != 0) throw new InvalidDataException("incomplete worker frame");
                        return null;
                    }
                }

                var newline = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
                var stop = newline < 0 ? _end : newline;
                var count = stop - _start;
                if (message.Length + count > MaxFrameBytes)
                    throw new InvalidDataException("worker frame exceeds 64 KiB");
                message.Write(_buffer, _start, count);
                _start = newline < 0 ? _end : stop + 1;
                if (newline >= 0)
                {
                    // JsonDocument may retain the input; this buffer belongs to one frame.
                    return JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length));
                }
            }
        }
    }

    internal static async ValueTask WriteAsync(Stream stream, object payload, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        if (bytes.Length > MaxFrameBytes) throw new InvalidDataException("worker frame exceeds 64 KiB");
        var frame = new byte[bytes.Length + 1];
        bytes.CopyTo(frame, 0);
        frame[^1] = (byte)'\n';
        await stream.WriteAsync(frame.AsMemory(), ct).ConfigureAwait(false);
    }

    internal static async Task<(JsonDocument? Reply, bool Connected)> RequestAsync(
        string name, object payload, int connectTimeoutMs, int responseTimeoutMs)
    {
        var connected = false;
        try
        {
            using var pipe = Client(name);
            await pipe.ConnectAsync(connectTimeoutMs).ConfigureAwait(false);
            connected = true;
            var reply = await ExchangeAsync(pipe, new Reader(pipe), payload, responseTimeoutMs).ConfigureAwait(false);
            return (reply, true);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException or OperationCanceledException
                                   or UnauthorizedAccessException or JsonException)
        {
            return (null, connected);
        }
    }

    internal static async Task<JsonDocument?> ExchangeAsync(Stream stream, Reader reader, object payload, int timeoutMs)
    {
        using var budget = new CancellationTokenSource(timeoutMs);
        await WriteAsync(stream, payload, budget.Token).ConfigureAwait(false);
        return await reader.ReadAsync(budget.Token).ConfigureAwait(false);
    }
}
