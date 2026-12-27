using System.IO.Pipes;
using System.Text;

namespace Flick.App.Services;

/// <summary>
/// Single-instance mutex + named pipe IPC exposed for <c>windows/Support</c>
/// CLI commands (SHOW, SAVE, SAVE:15, PAUSE, RESUME, QUIT, OPEN:path, STATUS).
/// </summary>
public sealed class SingleInstanceService : IDisposable
{
    public static string MutexName { get; } = $"Local\\Flick.SingleInstance.{Environment.UserName}";
    public static string PipeName { get; } = $"Flick.IPC.{Environment.UserName}";

    private readonly Mutex _mutex;
    private CancellationTokenSource? _serverCts;
    private bool _ownsMutex;

    public bool IsPrimaryInstance => _ownsMutex;

    /// <summary>
    /// Raised on a background thread when another instance or CLI command sends a message.
    /// Return a short status line response to send back over the pipe.
    /// </summary>
    public event Func<string, Task<string>>? CommandReceived;

    public SingleInstanceService()
    {
        _mutex = new Mutex(initiallyOwned: true, MutexName, out _ownsMutex);
    }

    public void StartServer()
    {
        if (!_ownsMutex || _serverCts is not null)
            return;

        _serverCts = new CancellationTokenSource();
        var token = _serverCts.Token;
        _ = Task.Run(() => RunServerLoopAsync(token), token);
    }

    private async Task RunServerLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 4,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 4096, 4096);

                await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                using var reader = new StreamReader(server, new UTF8Encoding(false), leaveOpen: true);
                using var writer = new StreamWriter(server, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };

                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                var command = await reader.ReadLineAsync(deadline.Token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(command))
                    continue;

                string reply = "OK";
                if (CommandReceived is not null)
                {
                    try { reply = await CommandReceived.Invoke(command).ConfigureAwait(false); }
                    catch (Exception ex) { reply = $"ERROR: {ex.Message}"; }
                }
                await writer.WriteLineAsync(reply.AsMemory(), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // Ignore transient client disconnects.
            }
        }
    }

    public static bool TrySendCommand(string command, out string response, int timeoutMs = 1500)
    {
        response = "";
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
            client.Connect(timeoutMs);
            using var writer = new StreamWriter(client, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(client, new UTF8Encoding(false), leaveOpen: true);
            writer.WriteLine(command);
            response = reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(45)).GetAwaiter().GetResult() ?? "";
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        try { _serverCts?.Cancel(); } catch { }
        _serverCts?.Dispose();
        if (_ownsMutex)
        {
            try { _mutex.ReleaseMutex(); } catch { }
            _ownsMutex = false;
        }
        _mutex.Dispose();
    }
}
