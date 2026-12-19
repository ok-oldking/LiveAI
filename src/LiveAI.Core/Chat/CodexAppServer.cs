using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using LiveAI.Core.Diagnostics;

namespace LiveAI.Core.Chat;

/// <summary>JSON-RPC connection to Codex's app server. Notifications may arrive on a worker thread.</summary>
internal interface ICodexAppServer : IAsyncDisposable
{
    Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token);
    event Action<string, JsonElement>? Notified;
}

/// <summary>A failed app-server call. <see cref="Refused"/> means the server answered with an error and is still running.</summary>
internal sealed class CodexAppServerException(string message, bool refused = false, int? code = null) : Exception(message)
{
    public bool Refused { get; } = refused;
    public int? Code { get; } = code;
}

/// <summary>Runs <c>codex app-server</c> over stdio. LiveAI never approves anything a turn asks for.</summary>
internal sealed class CodexAppServer : ICodexAppServer
{
    private readonly Process _process;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _write = new(1);
    private readonly Task _reader;
    private long _id;
    public event Action<string, JsonElement>? Notified;

    private CodexAppServer(Process process)
    {
        _process = process;
        _reader = Task.Run(ReadAsync);
    }

    /// <summary>Prefer the app server shipped with Desktop, then a native executable or npm shim on PATH.</summary>
    internal static string? FindCli(string? bundled, string path)
    {
        if (bundled != null && Path.IsPathFullyQualified(bundled) && File.Exists(bundled)) return bundled;
        foreach (var folder in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var directory = folder.Trim('"');
            if (!Path.IsPathFullyQualified(directory)) continue;
            foreach (var name in new[] { "codex.exe", "codex.cmd" })
            {
                try
                {
                    var file = Path.Combine(directory, name);
                    if (File.Exists(file)) return file;
                }
                catch (ArgumentException) { }
            }
        }
        return null;
    }

    public static async Task<CodexAppServer> StartAsync(CancellationToken token, string? bundled = null)
    {
        var cli = FindCli(bundled, Environment.GetEnvironmentVariable("PATH") ?? "")
            ?? throw new CodexAppServerException("Install Codex Desktop or make the Codex CLI available on PATH.");
        var utf8 = new UTF8Encoding(false);
        var process = Process.Start(new ProcessStartInfo(cli)
        {
            ArgumentList = { "app-server" },
            CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = utf8, StandardOutputEncoding = utf8, StandardErrorEncoding = utf8
        }) ?? throw new CodexAppServerException("Could not start the Codex app server.");
        process.ErrorDataReceived += (_, _) => { };
        process.BeginErrorReadLine();
        var server = new CodexAppServer(process);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            await server.CallAsync("initialize", new
            {
                clientInfo = new { name = "LiveAI", version = typeof(CodexAppServer).Assembly.GetName().Version!.ToString() },
                // The queue methods that let Codex Desktop run LiveAI's messages are experimental.
                capabilities = new { experimentalApi = true }
            }, deadline.Token);
            await server.WriteAsync(new { jsonrpc = "2.0", method = "initialized" }, deadline.Token);
            return server;
        }
        catch
        {
            await server.DisposeAsync();
            throw;
        }
    }

    public async Task<JsonElement> CallAsync(string method, object parameters, CancellationToken token)
    {
        var id = Interlocked.Increment(ref _id);
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = reply;
        try
        {
            await WriteAsync(new { jsonrpc = "2.0", id, method, @params = parameters }, token);
            var response = await reply.Task.WaitAsync(token);
            if (response.Prop("error") is { ValueKind: JsonValueKind.Object } error)
                throw new CodexAppServerException(error.Str("message", "The Codex app server refused the request."), refused: true,
                    code: error.Prop("code") is { ValueKind: JsonValueKind.Number } code && code.TryGetInt32(out var n) ? n : null);
            return response.Prop("result");
        }
        finally { _pending.TryRemove(id, out _); }
    }

    private async Task WriteAsync(object message, CancellationToken token)
    {
        await _write.WaitAsync(token);
        try
        {
            await _process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(), token);
            await _process.StandardInput.FlushAsync(token);
        }
        finally { _write.Release(); }
    }

    private async Task ReadAsync()
    {
        try
        {
            while (await _process.StandardOutput.ReadLineAsync() is { } line)
            {
                JsonElement message;
                try { message = JsonSerializer.Deserialize<JsonElement>(line); }
                catch (JsonException) { continue; }
                var method = message.Str("method");
                var hasId = message.Prop("id").ValueKind is JsonValueKind.Number or JsonValueKind.String;
                if (method.Length == 0)
                {
                    if (hasId && message.Num("id") is { } id && _pending.TryGetValue((long)id, out var reply))
                        reply.TrySetResult(message);
                }
                else if (hasId) await DeclineAsync(message, method);
                else
                {
                    try { Notified?.Invoke(method, message.Prop("params")); }
                    catch (Exception error) { Log.Warning($"Codex notification handler failed ({error.GetType().Name})."); }
                }
            }
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException or InvalidOperationException) { }
        foreach (var pending in _pending.Values)
            pending.TrySetException(new CodexAppServerException("The Codex app server stopped."));
    }

    // Approvals and questions need a person at Codex. LiveAI declines them so a turn cannot hang.
    private async Task DeclineAsync(JsonElement request, string method)
    {
        Log.Warning($"Declined a Codex request LiveAI cannot answer ({method}).");
        try
        {
            await WriteAsync(new
            {
                jsonrpc = "2.0", id = request.Prop("id"),
                error = new { code = -32601, message = "LiveAI cannot answer this request." }
            }, CancellationToken.None);
        }
        catch (Exception error) when (error is IOException or ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.StandardInput.Close();
                if (!_process.WaitForExit(1000)) _process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or System.ComponentModel.Win32Exception) { }
        await _reader.WaitAsync(TimeSpan.FromSeconds(2)).ContinueWith(_ => { });
        _process.Dispose();
        _write.Dispose();
    }
}
