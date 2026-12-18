using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace LiveAI.Core.Chat;

internal sealed class ClaudeError(string message) : Exception(message);

/// <summary>One hidden print-mode process per turn. Only the session ID and options go on the command line.</summary>
internal static class ClaudeCli
{
    public const string Missing = "Install Claude Code or Claude Desktop and sign in to Claude Code.";
    public const string Failed = "Claude Code could not finish the reply.";
    private static readonly UTF8Encoding Utf8 = new(false);

    internal static IEnumerable<string> DesktopHomes()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Claude-Data");
        if (Directory.Exists(root))
            foreach (var folder in Directory.EnumerateDirectories(root, "claude_*")) yield return folder;
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Claude");
    }

    internal static string? Find()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var folders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Append(Path.Combine(home, ".local", "bin"));
        foreach (var folder in folders)
        {
            var dir = folder.Trim('"');
            if (!Path.IsPathFullyQualified(dir)) continue;
            var path = Path.Combine(dir, OperatingSystem.IsWindows() ? "claude.exe" : "claude");
            if (File.Exists(path)) return path;
        }
        // The Windows Store desktop app ships a versioned native CLI outside PATH.
        return DesktopHomes().Select(h => Path.Combine(h, "claude-code")).Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "claude.exe", new EnumerationOptions
            {
                RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true
            })).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
    }

    internal static ProcessStartInfo Command(string exe, string folder, string id, bool resume)
    {
        var info = new ProcessStartInfo(exe)
        {
            WorkingDirectory = folder, CreateNoWindow = true, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = Utf8, StandardOutputEncoding = Utf8, StandardErrorEncoding = Utf8,
            ArgumentList =
            {
                "-p", "--safe-mode", "--tools", "", "--strict-mcp-config", "--no-chrome",
                "--disable-slash-commands", "--input-format", "stream-json", "--output-format", "stream-json",
                "--verbose", "--include-partial-messages", resume ? "--resume" : "--session-id", id
            }
        };
        info.Environment["DISABLE_AUTOUPDATER"] = "1";
        return info;
    }

    internal static string Input(ChatRequest request)
    {
        var content = new List<object>();
        foreach (var picture in request.Pictures)
            content.Add(new { type = "image", source = new { type = "base64", media_type = "image/webp", data = picture } });
        content.Add(new { type = "text", text = request.Text });
        return JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content } });
    }

    internal static async Task RunAsync(ProcessStartInfo info, ChatRequest request, string id,
        Action sent, Action<string> update, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(info) ?? throw new ClaudeError(Missing);
        try
        {
            // Drain diagnostics separately. They can contain private paths and prompt text.
            var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            await process.StandardInput.WriteLineAsync(Input(request).AsMemory(), token);
            process.StandardInput.Close();
            var stream = new ClaudeStream(id, sent, update);
            while (await process.StandardOutput.ReadLineAsync(token) is { } line)
            {
                if (line.Length == 0) continue;
                using var json = JsonDocument.Parse(line);
                stream.Accept(json.RootElement);
            }
            await process.WaitForExitAsync(token);
            await drain;
            if (!stream.Finished || process.ExitCode != 0) throw new ClaudeError(Failed);
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync();
            }
        }
    }
}

internal sealed class ClaudeStream(string id, Action sent, Action<string> update)
{
    private readonly StringBuilder _text = new();
    private bool _sent;
    public bool Finished { get; private set; }

    public void Accept(JsonElement row)
    {
        if (row.Str("session_id") is { Length: > 0 } session && session != id)
            throw new ClaudeError("The chat changed. Check the conversation before retrying.");
        if (row.Bool("is_error") || row.Str("error").Length > 0)
            throw new ClaudeError(row.Str("error") == "authentication_failed" ? ClaudeCli.Missing : ClaudeCli.Failed);
        if (!_sent && row.Str("session_id") == id)
        {
            _sent = true;
            sent();
        }
        switch (row.Str("type"))
        {
            case "stream_event":
                var delta = row.Prop("event").Prop("delta");
                if (delta.Str("type") == "text_delta") update(_text.Append(delta.Str("text")).ToString());
                break;
            case "assistant" when _text.Length == 0:
                foreach (var part in row.Prop("message").Items("content"))
                    if (part.Str("type") == "text") _text.Append(part.Str("text"));
                if (_text.Length > 0) update(_text.ToString());
                break;
            case "result":
                if (!_sent || row.Str("subtype") != "success") throw new ClaudeError(ClaudeCli.Failed);
                var final = row.Str("result");
                if (final.Length == 0 && _text.Length == 0) throw new ClaudeError(ClaudeCli.Failed);
                if (final.Length > 0 && !_text.Equals(final)) update(final);
                Finished = true;
                break;
        }
    }
}
