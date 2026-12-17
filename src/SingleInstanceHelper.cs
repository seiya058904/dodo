using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PaperTodo;

public sealed class SingleInstanceHelper : IDisposable
{
    // Outlast the primary's two-second stalled-read deadline, including retry delays:
    // 12 * 180 + 11 * 70 = 2930 ms. Successful connections still return immediately.
    private const int MaxCommandBytes = 64 * 1024;
    private const int SignalRetryCount = 12;
    private const int SignalConnectTimeoutMs = 180;
    private const int SignalRetryDelayMs = 70;

    private readonly string _mutexName;
    private readonly string _pipeName;
    private readonly TimeSpan _commandReadTimeout;
    private Mutex? _mutex;
    private bool _ownsMutex;
    private CancellationTokenSource? _listenerCts;
    private Task? _listenerTask;
    private bool _disposed;

    public SingleInstanceHelper(string mutexName, string pipeName)
        : this(mutexName, pipeName, TimeSpan.FromSeconds(2))
    {
    }

    internal SingleInstanceHelper(string mutexName, string pipeName, TimeSpan commandReadTimeout)
    {
        if (commandReadTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(commandReadTimeout));
        }
        _mutexName = mutexName;
        _pipeName = pipeName;
        _commandReadTimeout = commandReadTimeout;
    }

    public bool TryAcquire()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(SingleInstanceHelper));

        try
        {
            _mutex = new Mutex(true, _mutexName, out var createdNew);
            _ownsMutex = createdNew;
            return createdNew;
        }
        catch
        {
            _mutex?.Dispose();
            _mutex = null;
            _ownsMutex = false;
            return false;
        }
    }

    // 0: handled successfully; 1: host rejected/failed; 2: no confirmed response/delivery.
    // Only acknowledged commands wait for execution. Ordinary activation remains fire-and-forget.
    public int SignalPrimaryInstance(IReadOnlyList<string> args, bool waitForResult = false)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(SingleInstanceHelper));
        var message = (waitForResult ? "RESULT " : "") + EncodeArgs(args);
        if (message.Length > MaxCommandBytes) return 2; // Base64 plus optional ASCII prefix
        for (var attempt = 0; attempt < SignalRetryCount; attempt++)
        {
            using var client = new NamedPipeClientStream(
                ".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try { client.Connect(SignalConnectTimeoutMs); }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
            {
                if (attempt == SignalRetryCount - 1) return 2;
                Thread.Sleep(SignalRetryDelayMs);
                continue;
            }

            // Once connected, never replay a command whose result might simply have been lost.
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                client.WriteAsync(Encoding.UTF8.GetBytes(message + "\n"), timeout.Token).AsTask().GetAwaiter().GetResult();
                if (!waitForResult) return 0;
                var reply = ReadLineAsync(client, 16, timeout.Token).GetAwaiter().GetResult();
                return bool.TryParse(reply, out var succeeded) ? (succeeded ? 0 : 1) : 2;
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException)
            {
                return 2;
            }
        }
        return 2;
    }

    public void StartListener(Func<IReadOnlyList<string>, bool> onCommandSignal)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(SingleInstanceHelper));

        _listenerCts = new CancellationTokenSource();
        var token = _listenerCts.Token;

        _listenerTask = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(
                        _pipeName,
                        PipeDirection.InOut,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                    await server.WaitForConnectionAsync(token);

                    // One tiny local command per connection. A stalled peer must not monopolize
                    // the listener, and shutdown must cancel a peer already connected to the pipe.
                    using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    readTimeout.CancelAfter(_commandReadTimeout);
                    string? message;
                    try
                    {
                        message = await ReadLineAsync(server, MaxCommandBytes, readTimeout.Token);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        // Only this peer timed out. Dispose its pipe and accept the next client.
                        continue;
                    }
                    token.ThrowIfCancellationRequested();
                    if (message == null) continue;
                    var wantsResult = message.StartsWith("RESULT ", StringComparison.Ordinal);
                    var args = DecodeArgs(wantsResult ? message[7..] : message);
                    if (args == null) continue;
                    readTimeout.CancelAfter(Timeout.InfiniteTimeSpan);
                    bool succeeded;
                    try { succeeded = onCommandSignal(args); }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Trace.WriteLine($"PaperTodo command failed: {ex}");
                        succeeded = false;
                    }
                    if (wantsResult)
                    {
                        readTimeout.CancelAfter(_commandReadTimeout);
                        await server.WriteAsync(succeeded ? "True\n"u8.ToArray() : "False\n"u8.ToArray(), readTimeout.Token);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    try
                    {
                        await Task.Delay(200, token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
        }, token);
    }

    private static async Task<string?> ReadLineAsync(Stream stream, int limit, CancellationToken token)
    {
        // Accept a legacy UTF-8 BOM and CRLF. Never dispatch a truncated or oversized command.
        var buffer = new byte[Math.Min(limit + 5, 1024)];
        int length = 0;
        while (true)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(length), token).ConfigureAwait(false);
            if (read == 0) return null;
            int end = Array.IndexOf(buffer, (byte)'\n', length, read);
            if (end >= 0)
            {
                if (end > 0 && buffer[end - 1] == '\r') end--;
                int start = buffer.AsSpan(0, end).StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
                return end - start <= limit ? Encoding.UTF8.GetString(buffer, start, end - start) : null;
            }
            length += read;
            if (length == limit + 5) return null;
            if (length == buffer.Length) Array.Resize(ref buffer, Math.Min(length * 2, limit + 5));
        }
    }

    private static string EncodeArgs(IReadOnlyList<string> args) =>
        Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(args));

    private static IReadOnlyList<string>? DecodeArgs(string message)
    {
        if (string.Equals(message, "SHOW", StringComparison.OrdinalIgnoreCase)) return [];
        try
        {
            var args = JsonSerializer.Deserialize<string[]>(Convert.FromBase64String(message));
            return args != null && !args.Contains(null) ? args : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException) { return null; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            var listenerCts = _listenerCts;
            _listenerCts = null;
            listenerCts?.Cancel();
            if (listenerCts != null)
            {
                if (_listenerTask == null)
                {
                    listenerCts.Dispose();
                }
                else
                {
                    // Do not join here: a completed command can itself be waiting on the UI.
                    _ = _listenerTask.ContinueWith(completed =>
                    {
                        _ = completed.Exception;
                        listenerCts.Dispose();
                    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
            }
        }
        catch
        {
            // ignored
        }

        try
        {
            if (_ownsMutex)
            {
                _mutex?.ReleaseMutex();
            }
        }
        catch
        {
            // ignored
        }

        try
        {
            _mutex?.Dispose();
        }
        catch
        {
            // ignored
        }
    }
}
