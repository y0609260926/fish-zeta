using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using CommunityToolkit.HighPerformance.Buffers;
using FishZeta.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace FishZeta.Services;

public sealed class SingleInstanceIpcService : IDisposable
{
    public const string DefaultPipeName = "FishZeta_Ipc_v1";

    private readonly string _pipeName;
    private readonly ILogger<SingleInstanceIpcService> _logger;
    private CancellationTokenSource? _cts;
    private int _disposed;

    [ActivatorUtilitiesConstructor]
    public SingleInstanceIpcService(ILogger<SingleInstanceIpcService> logger) : this(DefaultPipeName, logger)
    {
    }

    public SingleInstanceIpcService(string? pipeName = null, ILogger<SingleInstanceIpcService>? logger = null)
    {
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? DefaultPipeName : pipeName;
        _logger = logger ?? NullLogger<SingleInstanceIpcService>.Instance;
    }

    public void StartServer(Func<IpcCommandRequest, IpcCommandResponse> handler)
    {
        if (Volatile.Read(ref _disposed) != 0 || _cts is not null)
            return;

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        LogMessages.LogIpcServerStarted(_logger, _pipeName);
        // ManualResetEventSlim without WaitHandle allocates no OS kernel handle, so leaving it
        // GC-managed avoids ObjectDisposedException on subsequent server loop iterations.
        var ready = new ManualResetEventSlim(false);
        Task.Run(() => ServerLoopAsync(handler, ready, ct), CancellationToken.None)
            .SafeFireAndForget(_logger, "SingleInstanceIpcServer");
        ready.Wait(TimeSpan.FromSeconds(1));
    }

    private const int MaxIpcLineLength = 16 * 1024;

    private async Task ServerLoopAsync(
        Func<IpcCommandRequest, IpcCommandResponse> handler,
        ManualResetEventSlim ready,
        CancellationToken ct)
    {
        var readySignaled = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 4,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                if (!readySignaled)
                {
                    readySignaled = true;
                    ready.Set();
                }

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connCts.CancelAfter(TimeSpan.FromSeconds(5));
                var connCt = connCts.Token;

                using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                using var writer = new StreamWriter(server, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = false };

                var line = await ReadBoundedLineAsync(reader, MaxIpcLineLength, connCt).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                IpcCommandResponse response;
                try
                {
                    var req = JsonSerializer.Deserialize(line, FishZetaJsonContext.Default.IpcCommandRequest);
                    response = req is null
                        ? new IpcCommandResponse(false, "Invalid IPC request payload.")
                        : handler(req);
                }
                catch (Exception ex)
                {
                    response = new IpcCommandResponse(false, ex.Message);
                }

                var respJson = SerializeCompactLine(response, FishZetaJsonContext.Default.IpcCommandResponse);
                await writer.WriteLineAsync(respJson.AsMemory(), connCt).ConfigureAwait(false);
                await writer.FlushAsync(connCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                // Per-connection timeout; drop stalled client and continue accepting
            }
            catch (Exception ex)
            {
                LogMessages.LogBackgroundTaskFailed(_logger, ex, "IpcServerIteration");
            }
        }

        if (!readySignaled)
        {
            ready.Set();
        }
    }

    private static async Task<string?> ReadBoundedLineAsync(StreamReader reader, int maxChars, CancellationToken ct)
    {
        var sb = new StringBuilder(256);
        var buf = new char[256];
        while (sb.Length < maxChars)
        {
            var read = await reader.ReadAsync(buf.AsMemory(0, Math.Min(buf.Length, maxChars - sb.Length)), ct).ConfigureAwait(false);
            if (read == 0)
                return sb.Length > 0 ? sb.ToString() : null;

            for (var i = 0; i < read; i++)
            {
                var ch = buf[i];
                if (ch == '\n')
                    return sb.ToString().TrimEnd('\r');
                sb.Append(ch);
            }
        }

        return null;
    }

    public static IpcCommandResponse? TrySendCommand(
        string command,
        string? arg = null,
        string? pipeName = null,
        int timeoutMs = 2000)
    {
        try
        {
            using var cts = new CancellationTokenSource(Math.Max(500, timeoutMs + 2000));
            using var client = new NamedPipeClientStream(
                ".",
                string.IsNullOrWhiteSpace(pipeName) ? DefaultPipeName : pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous);

            client.Connect(timeoutMs);

            using var writer = new StreamWriter(client, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(client, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);

            var payload = SerializeCompactLine(new IpcCommandRequest(command, arg), FishZetaJsonContext.Default.IpcCommandRequest);
            var payloadBytes = Encoding.UTF8.GetBytes(payload + "\n");
            client.Write(payloadBytes, 0, payloadBytes.Length);
            client.Flush();

            var readTimeout = Math.Max(500, timeoutMs + 2000);
            string? respLine = null;
            using var done = new ManualResetEventSlim(false);
            var readThread = new Thread(() =>
            {
                try
                {
                    respLine = ReadBoundedLineSync(reader, MaxIpcLineLength);
                }
                catch
                {
                    respLine = null;
                }
                finally
                {
                    try { done.Set(); } catch (ObjectDisposedException) { }
                }
            })
            {
                IsBackground = true,
                Name = "FishZeta.IpcClientRead"
            };
            readThread.Start();

            if (!done.Wait(readTimeout))
            {
                try { client.Dispose(); } catch { }
                return null;
            }

            if (string.IsNullOrWhiteSpace(respLine))
                return null;

            return JsonSerializer.Deserialize(respLine, FishZetaJsonContext.Default.IpcCommandResponse);
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadBoundedLineSync(StreamReader reader, int maxChars)
    {
        var sb = new StringBuilder(256);
        var buf = new char[256];
        while (sb.Length < maxChars)
        {
            var read = reader.Read(buf, 0, Math.Min(buf.Length, maxChars - sb.Length));
            if (read == 0)
                return sb.Length > 0 ? sb.ToString() : null;

            for (var i = 0; i < read; i++)
            {
                var ch = buf[i];
                if (ch == '\n')
                    return sb.ToString().TrimEnd('\r');
                sb.Append(ch);
            }
        }

        return null;
    }

    private static string SerializeCompactLine<T>(T value, JsonTypeInfo<T> typeInfo)
    {
        using var buffer = new ArrayPoolBufferWriter<byte>(256);
        using (var jsonWriter = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false }))
        {
            JsonSerializer.Serialize(jsonWriter, value, typeInfo);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_cts is not null)
        {
            try { _cts.Cancel(); } catch { }
            _cts = null;
        }
    }
}
