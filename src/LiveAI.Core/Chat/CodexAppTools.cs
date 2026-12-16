using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LiveAI.Core.Chat;

internal interface ICodexAppTools : IAsyncDisposable
{
    Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken token) => Task.FromResult<IReadOnlyList<string>>([]);
    Task<JsonElement> CallAsync(string name, object arguments, CancellationToken token);
}

/// <summary>Single-reader MCP stdio client for the desktop session inherited by LiveAI.</summary>
internal sealed class CodexAppTools(string node, string directory, string threadId, string home) : ICodexAppTools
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
        return folder == null ? null : new CodexAppTools(node, folder, id, home);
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

    public async Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken token)
    {
        // A selected MCP thread has already initialized the server with list_threads.
        if (_server == null) return [];
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var tools = await RpcAsync("tools/list", new { }, deadline.Token);
        var send = tools.Items("tools").FirstOrDefault(t => t.Str("name") == "send_message_to_thread");
        var model = send.Prop("inputSchema").Prop("properties").Prop("model");
        var ids = ModelIds(model);
        if (ids.Count > 0 || model.Str("type") != "string") return ids;

        // Some sessions expose a plain "Codex only" string parameter. Use the
        // local host's visible models without touching another chat's composer.
        try
        {
            await using var stream = File.OpenRead(Path.Combine(home, "models_cache.json"));
            using var cache = await JsonDocument.ParseAsync(stream, cancellationToken: token);
            return CachedModelIds(cache.RootElement);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    internal static IReadOnlyList<string> CachedModelIds(JsonElement cache) =>
        cache.Items("models").Where(m => m.Str("visibility") == "list")
            .OrderBy(m => m.Num("priority") ?? double.MaxValue)
            .Select(m => m.Str("slug")).Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList();

    internal static IReadOnlyList<string> ModelIds(JsonElement model)
    {
        var ids = model.Items("enum").Where(v => v.ValueKind == JsonValueKind.String)
            .Select(v => v.GetString()!).Where(v => v.Length > 0).ToList();
        if (ids.Count != 0) return ids;
        // Some desktop builds advertise IDs only in the model parameter description.
        return Regex.Matches(model.Str("description"), @"\bgpt-[a-z0-9.-]+(?=\s*\()", RegexOptions.CultureInvariant)
            .Select(match => match.Value).Distinct().ToList();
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
