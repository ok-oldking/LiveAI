using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LiveAI.Core.Diagnostics;

namespace LiveAI.Core.Voice;

/// <summary>A speech model file found in an audio.cpp installation.</summary>
public sealed record AudioCppModel(string Path, string Family, string DisplayName, IReadOnlyList<string> Modes, JsonObject Options)
{
    public bool Streaming => Modes.Contains("streaming");
    public string Label => $"{DisplayName} · {System.IO.Path.GetFileName(Path)}";
}

public sealed class GpuFailureException(string message) : Exception(message);

/// <summary>
/// Finds an existing audio.cpp installation's server and speech models. Nothing is installed:
/// the user points LiveAI at a folder they unpacked themselves.
/// </summary>
public static class AudioCppInstallation
{
    public static string ServerName => OperatingSystem.IsWindows() ? "audiocpp_server.exe" : "audiocpp_server";
    private static readonly string[] SpeechTasks = ["tts", "clone"];
    private static readonly string[] EntryOptionKeys = ["load_options", "session_options", "default_request_options"];

    /// <summary>The server at the top level or up to two folders deep; a complete CUDA build wins.</summary>
    public static string? FindServer(string installation)
    {
        if (string.IsNullOrWhiteSpace(installation) || !Directory.Exists(installation)) return null;
        var candidates = new List<string>();
        void Add(string folder)
        {
            var server = Path.Combine(folder, ServerName);
            if (File.Exists(server) && !candidates.Contains(server)) candidates.Add(server);
        }
        Add(installation);
        try
        {
            var children = Directory.GetDirectories(installation).Order().ToList();
            foreach (var child in children) Add(child);
            foreach (var child in children)
                foreach (var grandchild in Directory.GetDirectories(child).Order()) Add(grandchild);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return candidates.FirstOrDefault(s => MissingCudaRuntime(Path.GetDirectoryName(s)!) is null) ?? candidates.FirstOrDefault();
    }

    public static string Backend(string serverFolder)
    {
        bool Has(string pattern) => Directory.Exists(serverFolder) && Directory.EnumerateFiles(serverFolder, pattern).Any();
        if (Has("ggml-cuda.dll") || Has("libggml-cuda.*")) return "cuda";
        if (Has("ggml-vulkan.dll") || Has("libggml-vulkan.*")) return "vulkan";
        return "cpu";
    }

    public static string? MissingCudaRuntime(string serverFolder)
    {
        if (!OperatingSystem.IsWindows() || Backend(serverFolder) != "cuda") return null;
        foreach (var pattern in new[] { "cudart64_*.dll", "cublas64_*.dll" })
            if (!Directory.EnumerateFiles(serverFolder, pattern).Any()) return pattern;
        return null;
    }

    /// <summary>Speech models under "models" beside the installation or the server.</summary>
    public static IReadOnlyList<AudioCppModel> ListModels(string installation)
    {
        if (string.IsNullOrWhiteSpace(installation) || !Directory.Exists(installation)) return [];
        var server = FindServer(installation);
        var serverFolder = server is null ? null : Path.GetDirectoryName(server);
        var folders = new List<string>();
        foreach (var folder in new[] { Path.Combine(installation, "models"), serverFolder is null ? null : Path.Combine(serverFolder, "models") })
            if (folder is not null && Directory.Exists(folder) && !folders.Contains(Path.GetFullPath(folder), StringComparer.OrdinalIgnoreCase))
                folders.Add(Path.GetFullPath(folder));
        var configured = ConfiguredOptions(installation, serverFolder);
        var models = new List<AudioCppModel>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in folders)
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(folder, "*.gguf", SearchOption.AllDirectories).Order().ToList(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
            foreach (var file in files)
            {
                var full = Path.GetFullPath(file);
                if (!seen.Add(full)) continue;
                var spec = ReadModelSpec(full);
                if (spec is null) continue;
                if (spec["tasks"] is JsonArray tasks && !tasks.Any(t => SpeechTasks.Contains(t?.GetValue<string>())))
                    continue;
                var modes = spec["modes"] is JsonArray m && m.Count > 0
                    ? m.Select(x => x?.ToString() ?? "").ToList() : ["offline"];
                var family = spec["family"]!.GetValue<string>();
                var display = spec["display_name"]?.ToString();
                models.Add(new AudioCppModel(full, family, string.IsNullOrEmpty(display) ? family : display, modes,
                    configured.GetValueOrDefault(full) ?? new JsonObject()));
            }
        }
        return models;
    }

    private static Dictionary<string, JsonObject> ConfiguredOptions(string root, string? serverFolder)
    {
        var options = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in new[] { root, serverFolder }.Where(f => f is not null).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var config = Path.Combine(folder!, "server.json");
            if (!File.Exists(config)) continue;
            try
            {
                if (JsonNode.Parse(File.ReadAllText(config))?["models"] is not JsonArray entries) continue;
                foreach (var entry in entries.OfType<JsonObject>())
                {
                    if (entry["path"]?.GetValueKind() != JsonValueKind.String) continue;
                    var path = entry["path"]!.GetValue<string>();
                    var full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(folder!, path));
                    if (options.ContainsKey(full)) continue;
                    var picked = new JsonObject();
                    foreach (var key in EntryOptionKeys)
                        if (entry[key] is JsonObject value) picked[key] = value.DeepClone();
                    options[full] = picked;
                }
            }
            catch (Exception error) when (error is IOException or JsonException) { }
        }
        return options;
    }

    /// <summary>The audio.cpp model spec in a GGUF header, read without loading weights.</summary>
    public static JsonObject? ReadModelSpec(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = new BinaryReader(stream, Encoding.UTF8);
            if (Encoding.ASCII.GetString(reader.ReadBytes(4)) != "GGUF") return null;
            reader.ReadUInt32(); // version
            reader.ReadUInt64(); // tensor count
            var valueCount = reader.ReadUInt64();
            var family = "";
            JsonObject? spec = null;
            for (ulong i = 0; i < valueCount; i++)
            {
                var key = ReadString(reader);
                var type = reader.ReadUInt32();
                if (key is "audiocpp.model_spec.family" or "audiocpp.model_spec.json" && type == 8)
                {
                    var value = ReadString(reader);
                    if (key.EndsWith("family")) family = value;
                    else
                    {
                        try { spec = JsonNode.Parse(value) as JsonObject; } catch (JsonException) { spec = null; }
                        spec ??= new JsonObject();
                    }
                    if (family.Length > 0 && spec is not null) break;
                }
                else SkipValue(reader, type);
            }
            spec ??= new JsonObject();
            if (family.Length == 0) family = spec["family"]?.ToString() ?? "";
            if (family.Length == 0) return null;
            spec["family"] = family;
            return spec;
        }
        catch (Exception error) when (error is IOException or EndOfStreamException or InvalidDataException or UnauthorizedAccessException or OverflowException)
        {
            return null;
        }
    }

    private static readonly Dictionary<uint, int> ScalarSizes = new()
    {
        [0] = 1, [1] = 1, [2] = 2, [3] = 2, [4] = 4, [5] = 4, [6] = 4, [7] = 1, [10] = 8, [11] = 8, [12] = 8,
    };

    private static string ReadString(BinaryReader reader)
    {
        var length = checked((int)reader.ReadUInt64());
        return Encoding.UTF8.GetString(reader.ReadBytes(length));
    }

    private static void SkipValue(BinaryReader reader, uint type)
    {
        if (type == 8) reader.BaseStream.Seek(checked((long)reader.ReadUInt64()), SeekOrigin.Current);
        else if (type == 9)
        {
            var itemType = reader.ReadUInt32();
            var count = reader.ReadUInt64();
            if (ScalarSizes.TryGetValue(itemType, out var size)) reader.BaseStream.Seek(checked((long)count * size), SeekOrigin.Current);
            else for (ulong i = 0; i < count; i++) SkipValue(reader, itemType);
        }
        else if (ScalarSizes.TryGetValue(type, out var size)) reader.BaseStream.Seek(size, SeekOrigin.Current);
        else throw new InvalidDataException($"Unknown GGUF value type {type}");
    }

    /// <summary>NVIDIA GPUs numbered like nvidia-smi (empty when it is not installed).</summary>
    public static IReadOnlyList<(int Index, string Name)> NvidiaGpus()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("nvidia-smi", "--query-gpu=index,name --format=csv,noheader,nounits")
            {
                RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
            });
            if (process is null) return [];
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(5_000);
            return output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Split(',', 2))
                .Where(parts => parts.Length == 2 && int.TryParse(parts[0].Trim(), out _))
                .Select(parts => (int.Parse(parts[0].Trim()), parts[1].Trim()))
                .OrderBy(gpu => gpu.Item1).ToList();
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { return []; }
    }
}

public sealed record AudioCppSettings(string Installation, string ModelPath, int GpuIndex, string ReferenceAudio, string ReferenceText, long Seed);

/// <summary>
/// Runs the installation's audiocpp_server with a config of LiveAI's own for the chosen model
/// and requests speech from its OpenAI-style /v1/audio/speech endpoint.
/// </summary>
public sealed class AudioCppSpeechServer : ISpeechSynthesizer, IDisposable
{
    private const string ModelId = "liveai";

    /// <summary>Called with each server process right after it starts (the platform ends it with the app).</summary>
    public Action<Process>? ServerStarted { get; init; }
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan AudioTimeout = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly Queue<string> _serverOutput = new();
    private Process? _process;
    private int _port;
    private string _serverKey = "";
    private AudioCppModel? _model;

    public AudioCppSettings Settings { get; private set; } = new("", "", 0, "", "", -1);
    public int SampleRate { get; private set; }
    public string Device { get; private set; } = "";

    public void Configure(AudioCppSettings settings) => Settings = settings;

    public (bool Ok, string Message) Status()
    {
        var installation = Settings.Installation;
        if (string.IsNullOrWhiteSpace(installation)) return (false, "Choose an audio.cpp installation folder");
        var server = AudioCppInstallation.FindServer(installation);
        if (server is null) return (false, $"No {AudioCppInstallation.ServerName} was found in {installation}");
        var folder = Path.GetDirectoryName(server)!;
        var missing = AudioCppInstallation.MissingCudaRuntime(folder);
        if (missing is not null)
            return (false, $"The CUDA runtime ({missing}) is missing beside {server}. Extract the release's cudart zip into that folder.");
        if (string.IsNullOrWhiteSpace(Settings.ModelPath)) return (false, "Choose an audio.cpp speech model");
        var model = SelectedModel();
        if (model is null) return (false, $"The selected model is not a speech model in this installation: {Settings.ModelPath}");
        return (true, $"{model.DisplayName} ({model.Family}) · {(model.Streaming ? "streams audio" : "whole sentences")} · {AudioCppInstallation.Backend(folder).ToUpperInvariant()}");
    }

    private AudioCppModel? SelectedModel()
    {
        if (string.IsNullOrWhiteSpace(Settings.ModelPath)) return null;
        var wanted = Path.GetFullPath(Settings.ModelPath);
        return AudioCppInstallation.ListModels(Settings.Installation)
            .FirstOrDefault(m => string.Equals(m.Path, wanted, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Start (or reuse) the server and warm the model.</summary>
    public async Task EnsureStartedAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var server = AudioCppInstallation.FindServer(Settings.Installation);
            var key = $"{server}|{Settings.ModelPath}|{Settings.GpuIndex}";
            if (_process is { HasExited: false } && key == _serverKey) return;
            Stop();
            var (ok, message) = Status();
            if (!ok) throw new InvalidOperationException(message);
            var model = SelectedModel()!;
            var serverFolder = Path.GetDirectoryName(server)!;
            var backend = AudioCppInstallation.Backend(serverFolder);
            _port = FreePort();
            var config = WriteConfig(model, backend);
            var start = new ProcessStartInfo(server!, $"--config \"{config}\" --no-ui")
            {
                WorkingDirectory = serverFolder,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            var gpuIndex = Settings.GpuIndex;
            if (backend == "cuda")
            {
                // A saved GPU can disappear (an external GPU unplugged); the server then sees no
                // device and exits, so use the first GPU instead.
                var gpus = AudioCppInstallation.NvidiaGpus();
                if (gpus.Count > 0 && gpus.All(g => g.Index != gpuIndex))
                {
                    Log.Warning($"NVIDIA GPU {gpuIndex} is not present; using GPU {gpus[0].Index} ({gpus[0].Name})");
                    gpuIndex = gpus[0].Index;
                }
                // Number GPUs like nvidia-smi and show the server only the chosen one.
                start.Environment["CUDA_DEVICE_ORDER"] = "PCI_BUS_ID";
                start.Environment["CUDA_VISIBLE_DEVICES"] = gpuIndex.ToString();
            }
            lock (_serverOutput) _serverOutput.Clear();
            Log.Info($"Starting audio.cpp server {server} with {model.Path}");
            _process = Process.Start(start) ?? throw new InvalidOperationException("audio.cpp server did not start");
            ServerStarted?.Invoke(_process);
            _process.OutputDataReceived += (_, e) => RememberOutput(e.Data);
            _process.ErrorDataReceived += (_, e) => RememberOutput(e.Data);
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
            _serverKey = key;
            _model = model;

            var deadline = DateTime.UtcNow + StartupTimeout;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (_process.HasExited)
                {
                    _process.WaitForExit(); // flush the redirected output first
                    var error = ServerError($"audio.cpp server exited with code {_process.ExitCode}");
                    Stop();
                    throw new InvalidOperationException(error);
                }
                if (await HealthyAsync(ct)) break;
                if (DateTime.UtcNow > deadline)
                {
                    var error = ServerError($"audio.cpp model loading timed out after {StartupTimeout.TotalSeconds:0} seconds");
                    Stop();
                    throw new TimeoutException(error);
                }
                await Task.Delay(250, ct);
            }
            // A short request warms the GPU and reports the sample rate raw PCM does not carry.
            using (var response = await RequestAsync("Hello.", streaming: false, -1, ct))
            {
                var wav = await response.Content.ReadAsByteArrayAsync(ct);
                SampleRate = Wav.Decode(wav).SampleRate;
            }
            Device = backend == "cuda"
                ? AudioCppInstallation.NvidiaGpus().FirstOrDefault(g => g.Index == gpuIndex).Name ?? "CUDA"
                : backend.ToUpperInvariant();
            Log.Info($"audio.cpp server is ready on {Device} at {SampleRate} Hz");
        }
        finally { _gate.Release(); }
    }

    private void RememberOutput(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        lock (_serverOutput)
        {
            _serverOutput.Enqueue(line);
            while (_serverOutput.Count > 40) _serverOutput.Dequeue();
        }
    }

    private string ServerError(string message)
    {
        lock (_serverOutput)
        {
            var errors = _serverOutput.Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase)
                                                  || l.Contains("failed", StringComparison.OrdinalIgnoreCase)).TakeLast(3).ToList();
            var tail = errors.Count > 0 ? errors : _serverOutput.TakeLast(2).ToList();
            return tail.Count > 0 ? $"{message}: {string.Join(" | ", tail)}" : message;
        }
    }

    private async Task<bool> HealthyAsync(CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(1_000);
            var health = await _http.GetFromJsonAsync<JsonElement>($"http://127.0.0.1:{_port}/health", timeout.Token);
            return health.ValueKind == JsonValueKind.Object && health.TryGetProperty("status", out var s) && s.GetString() == "ok";
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException) { return false; }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private string ConfigPath => Path.Combine(Path.GetTempPath(), "liveai-audiocpp", $"server-{_port}.json");

    private string WriteConfig(AudioCppModel model, string backend)
    {
        var entry = new JsonObject
        {
            ["id"] = ModelId,
            ["family"] = model.Family,
            ["path"] = model.Path,
            ["task"] = "tts",
            ["mode"] = model.Streaming ? "streaming" : "offline",
        };
        foreach (var (name, value) in model.Options) entry[name] = value?.DeepClone();
        var config = new JsonObject
        {
            ["host"] = "127.0.0.1",
            ["port"] = _port,
            ["backend"] = backend,
            // With only the chosen GPU visible, it is device 0 in the server.
            ["device"] = 0,
            ["lazy_load"] = false,
            ["max_loaded_models"] = 1,
            ["ui"] = false,
            ["models"] = new JsonArray(entry),
        };
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
        File.WriteAllText(ConfigPath, config.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return ConfigPath;
    }

    private static int HiggsMaxTokens(string text)
    {
        var cjk = text.Count(c => c is >= '一' and <= '鿿');
        var other = text.Count(c => !char.IsWhiteSpace(c) && c is not (>= '一' and <= '鿿'));
        return Math.Clamp(cjk * 14 + other * 4 + 100, 160, 1024);
    }

    private async Task<HttpResponseMessage> RequestAsync(string text, bool streaming, long seed, CancellationToken ct)
    {
        var payload = new JsonObject { ["model"] = ModelId, ["input"] = text };
        if (streaming) { payload["response_format"] = "pcm"; payload["stream_format"] = "audio"; }
        else payload["response_format"] = "wav";
        if (_model?.Family == "higgs_audio_tts")
        {
            payload["max_tokens"] = HiggsMaxTokens(text);
            // Avoid repeated CUDA graph re-warmups from the default "grow" policy.
            if (streaming) payload["stream_chunk_policy"] = "fixed";
        }
        if (Settings.ReferenceAudio.Length > 0)
        {
            payload["voice_ref"] = Path.GetFullPath(Settings.ReferenceAudio);
            if (Settings.ReferenceText.Length > 0) payload["reference_text"] = Settings.ReferenceText;
        }
        // audio.cpp takes the seed as a string so it can hold any uint64.
        if (seed >= 0) payload["seed"] = seed.ToString();
        var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{_port}/v1/audio/speech")
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.IsSuccessStatusCode) return response;
        var detail = await response.Content.ReadAsStringAsync(ct);
        response.Dispose();
        try { detail = JsonNode.Parse(detail)?["error"]?["message"]?.ToString() ?? detail; } catch (JsonException) { }
        if (detail.Contains("CUDA error")) throw new GpuFailureException($"audio.cpp request failed: {detail}");
        throw new InvalidOperationException($"audio.cpp request failed: {detail}");
    }

    /// <summary>Synthesize one sentence; yields mono float chunks at <see cref="SampleRate"/>.</summary>
    public async IAsyncEnumerable<float[]> SynthesizeAsync(string text, [EnumeratorCancellation] CancellationToken ct)
    {
        var cleaned = SpeechText.PrepareForTts(text);
        if (cleaned.Length == 0) yield break;
        for (var attempt = 0; ; attempt++)
        {
            var produced = false;
            await using var chunks = SynthesizeOnceAsync(cleaned, ct).GetAsyncEnumerator(ct);
            while (true)
            {
                float[] chunk;
                try
                {
                    if (!await chunks.MoveNextAsync()) yield break;
                    chunk = chunks.Current;
                }
                catch (Exception error) when (ShouldRetry(error, attempt, produced, ct))
                {
                    Log.Warning($"Restarting audio.cpp and retrying the sentence: {error.Message}");
                    Stop();
                    break;
                }
                produced = true;
                yield return chunk;
            }
        }
    }

    internal static bool ShouldRetry(Exception error, int attempt, bool produced, CancellationToken ct)
    {
        // Never replay audio already handed to the player.
        if (attempt != 0 || produced || ct.IsCancellationRequested) return false;
        // A GPU reset can kill the server after HTTP headers but before the first audio chunk.
        if (error is HttpRequestException { InnerException: IOException io }) error = io;
        return error is GpuFailureException
            or HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded }
            or IOException { InnerException: SocketException { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted } };
    }

    private async IAsyncEnumerable<float[]> SynthesizeOnceAsync(string text, [EnumeratorCancellation] CancellationToken ct)
    {
        await EnsureStartedAsync(ct);
        var model = _model;
        ct.ThrowIfCancellationRequested();
        var streaming = model!.Streaming;
        HttpResponseMessage response;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(AudioTimeout);
            response = await RequestAsync(text, streaming, Settings.Seed, timeout.Token);
        }
        catch (HttpRequestException error) when (!ct.IsCancellationRequested)
        {
            // A CUDA failure can abort the server mid-request instead of answering.
            if (_process is { HasExited: true }) throw new GpuFailureException(ServerError($"audio.cpp server stopped: {error.Message}"));
            throw;
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            Stop();
            throw new TimeoutException($"audio.cpp did not return audio within {AudioTimeout.TotalSeconds:0} seconds. The speech server was stopped; try again.");
        }
        using (response)
        {
            if (!streaming)
            {
                var wav = Wav.Decode(await response.Content.ReadAsByteArrayAsync(ct));
                if (wav.Samples.Length > 0) yield return wav.Samples;
                yield break;
            }
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[16384];
            var pending = new byte[1];
            var hasPending = false;
            while (true)
            {
                var read = await stream.ReadAsync(buffer, ct);
                if (read == 0) break;
                // A chunk can end inside a 16-bit sample.
                var bytes = buffer.AsSpan(0, read);
                var samples = new List<float>(read / 2 + 1);
                var index = 0;
                if (hasPending)
                {
                    samples.Add((short)(pending[0] | bytes[0] << 8) / 32768f);
                    index = 1;
                    hasPending = false;
                }
                for (; index + 1 < bytes.Length; index += 2)
                    samples.Add((short)(bytes[index] | bytes[index + 1] << 8) / 32768f);
                if (index < bytes.Length) { pending[0] = bytes[index]; hasPending = true; }
                if (samples.Count > 0) yield return samples.ToArray();
            }
        }
    }

    public void Stop()
    {
        var process = _process;
        _process = null;
        _serverKey = "";
        _model = null;
        SampleRate = 0;
        Device = "";
        if (process is not null)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(5_000);
                }
            }
            catch (InvalidOperationException) { }
            process.Dispose();
        }
        if (_port != 0)
        {
            try { File.Delete(ConfigPath); } catch (IOException) { }
        }
    }

    public void Dispose()
    {
        // Switching readers cancels warmup. Let it leave the startup section before stopping the process.
        _gate.Wait();
        try
        {
            Stop();
            _http.Dispose();
        }
        finally { _gate.Release(); }
    }
}

public static class Wav
{
    public static (float[] Samples, int SampleRate) Decode(byte[] data)
    {
        using var reader = new BinaryReader(new MemoryStream(data));
        if (Encoding.ASCII.GetString(reader.ReadBytes(4)) != "RIFF") throw new InvalidDataException("Not a WAV file");
        reader.ReadUInt32();
        if (Encoding.ASCII.GetString(reader.ReadBytes(4)) != "WAVE") throw new InvalidDataException("Not a WAV file");
        int channels = 1, rate = 0, bits = 16;
        while (reader.BaseStream.Position + 8 <= reader.BaseStream.Length)
        {
            var id = Encoding.ASCII.GetString(reader.ReadBytes(4));
            var size = (int)reader.ReadUInt32();
            if (id == "fmt ")
            {
                reader.ReadUInt16();
                channels = reader.ReadUInt16();
                rate = (int)reader.ReadUInt32();
                reader.ReadUInt32();
                reader.ReadUInt16();
                bits = reader.ReadUInt16();
                reader.BaseStream.Seek(size - 16, SeekOrigin.Current);
            }
            else if (id == "data")
            {
                if (bits != 16) throw new InvalidDataException($"Unsupported {bits}-bit WAV audio");
                // Streamed WAVs can carry a placeholder size; read what is there.
                var available = (int)Math.Min(size <= 0 ? int.MaxValue : size, reader.BaseStream.Length - reader.BaseStream.Position);
                var raw = reader.ReadBytes(available);
                var frames = raw.Length / 2 / channels;
                var samples = new float[frames];
                for (var f = 0; f < frames; f++)
                {
                    float sum = 0;
                    for (var c = 0; c < channels; c++)
                        sum += BitConverter.ToInt16(raw, (f * channels + c) * 2) / 32768f;
                    samples[f] = sum / channels;
                }
                return (samples, rate);
            }
            else reader.BaseStream.Seek(size + (size & 1), SeekOrigin.Current);
        }
        throw new InvalidDataException("The WAV file has no audio data");
    }
}
