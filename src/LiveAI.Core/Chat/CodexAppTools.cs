using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace LiveAI.Core.Chat;

internal interface ICodexAppTools : IAsyncDisposable
{
    Task<JsonElement> CallAsync(string name, object arguments, CancellationToken token);
}

/// <summary>Single-reader MCP stdio client for the desktop session inherited by LiveAI.</summary>
internal sealed class CodexAppTools(string node, string directory, string threadId) : ICodexAppTools
{
    private Process? _server;
    private int _id;

    public static ICodexAppTools? Discover()
    {
        var node = Environment.GetEnvironmentVariable("CODEX_MCP_NODE_PATH");
        var id = Environment.GetEnvironmentVariable("CODEX_THREAD_ID");
        if (string.IsNullOrWhiteSpace(id) || !File.Exists(node) || !Path.IsPathFullyQualified(node) ||
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CODEX_APP_TOOLS_PIPE_PATH"))) return null;
        var home = Environment.GetEnvironmentVariable("CODEX_HOME") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        var cache = Path.Combine(home, "plugins", "cache", "openai-bundled", "codex-app-tools");
        if (!Directory.Exists(cache)) return null;
        var folder = Directory.EnumerateDirectories(cache)
            .OrderByDescending(path => Version.TryParse(Path.GetFileName(path), out var version) ? version : null)
            .FirstOrDefault(path => File.Exists(Path.Combine(path, "server.mjs")) &&
                File.Exists(Path.Combine(path, ".codex-plugin", "plugin.json")));
        return folder == null ? null : new CodexAppTools(node, folder, id);
    }

    public async Task<JsonElement> CallAsync(string name, object arguments, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        try
        {
            ct.ThrowIfCancellationRequested();
            if (_server == null)
            {
                var utf8 = new UTF8Encoding(false);
                _server = Process.Start(new ProcessStartInfo(node)
                {
                    WorkingDirectory = directory,
                    ArgumentList = { "./server.mjs" },
                    CreateNoWindow = true, UseShellExecute = false,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardInputEncoding = utf8, StandardOutputEncoding = utf8
                }) ?? throw new IOException();
                _server.BeginErrorReadLine();
                var info = await RpcAsync("initialize", new
                {
                    protocolVersion = "2025-06-18", capabilities = new { },
                    clientInfo = new { name = "LiveAI", version = typeof(CodexAppTools).Assembly.GetName().Version!.ToString() }
                }, ct);
                if (info.Prop("serverInfo").Str("name") != "codex-app-tools") throw new InvalidDataException();
                await WriteAsync(new { jsonrpc = "2.0", method = "notifications/initialized", @params = new { } }, ct);
            }
            var result = await RpcAsync("tools/call", new
            {
                name, arguments, _meta = new Dictionary<string, string> { ["openai/threadId"] = threadId }
            }, ct);
            if (result.Bool("isError")) throw new InvalidDataException();
            return JsonSerializer.Deserialize<JsonElement>(result.Items("content").First(x => x.Str("type") == "text").Str("text"));
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    private Task WriteAsync(object message, CancellationToken token) =>
        _server!.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(), token);

    private async Task<JsonElement> RpcAsync(string method, object parameters, CancellationToken token)
    {
        var id = ++_id;
        await WriteAsync(new { jsonrpc = "2.0", id, method, @params = parameters }, token);
        while (await _server!.StandardOutput.ReadLineAsync(token) is { } line)
        {
            var response = JsonSerializer.Deserialize<JsonElement>(line);
            if (response.Num("id") != id) continue;
            if (response.Prop("result").ValueKind != JsonValueKind.Object) throw new InvalidDataException();
            return response.Prop("result");
        }
        throw new EndOfStreamException();
    }

    public async ValueTask DisposeAsync()
    {
        using var process = _server;
        _server = null;
        if (process == null) return;
        try
        {
            process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(1));
        }
        catch (Exception error) when (error is TimeoutException or IOException)
        {
            if (!process.HasExited) process.Kill();
        }
    }
}
