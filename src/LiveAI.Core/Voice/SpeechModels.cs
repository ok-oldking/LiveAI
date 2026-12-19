using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using LiveAI.Core.Diagnostics;

namespace LiveAI.Core.Voice;

public enum SpeechModelKind { ZipformerTransducer, Paraformer, NemoCtc, NemoTransducer, Kokoro }

public sealed record SpeechModelFile(string Name, long Size, string Sha256);

/// <summary>
/// A sherpa-onnx speech model LiveAI can download. Files are checked against
/// their SHA-256, so a mirror can only ever deliver the same files as the original.
/// </summary>
public sealed record SpeechModel(
    string Key,
    string Label,
    string Languages,
    SpeechModelKind Kind,
    string HuggingFaceRepo,
    string? ModelScopeRepo,
    IReadOnlyList<SpeechModelFile> Files,
    string ModelScopePathPrefix = "")
{
    public long Size => Files.Sum(f => f.Size);
    public string SizeLabel => $"{Size / 1024d / 1024:F0} MiB";
    public string ModelFile(string prefix) => Files.Single(f => f.Name.StartsWith(prefix, StringComparison.Ordinal)).Name;
}

/// <summary>Where models are downloaded from.</summary>
public sealed record SpeechModelSource(string Key, string Label)
{
    public const string HuggingFace = "huggingface";
    public const string HuggingFaceMirror = "hf-mirror";
    public const string ModelScope = "modelscope";

    public static IReadOnlyList<SpeechModelSource> All { get; } =
    [
        new(HuggingFace, "Hugging Face"),
        new(HuggingFaceMirror, "Hugging Face mirror (hf-mirror.com)"),
        new(ModelScope, "ModelScope (魔搭)"),
    ];

    /// <summary>ModelScope for Simplified Chinese, where it is usually much faster; Hugging Face otherwise.</summary>
    public static string Default(string uiLanguage) => uiLanguage == "zh" ? ModelScope : HuggingFace;

    /// <summary>The chosen source first, then the others, for a model; null where a source does not have it.</summary>
    public static IEnumerable<string> Order(string preferred)
    {
        yield return preferred;
        foreach (var source in preferred == ModelScope
                     ? new[] { HuggingFaceMirror, HuggingFace }
                     : new[] { HuggingFace, HuggingFaceMirror, ModelScope })
            if (source != preferred) yield return source;
    }

    public static string? Url(string source, SpeechModel model, string file) => source switch
    {
        HuggingFace => $"https://huggingface.co/{model.HuggingFaceRepo}/resolve/main/{file}",
        HuggingFaceMirror => $"https://hf-mirror.com/{model.HuggingFaceRepo}/resolve/main/{file}",
        ModelScope when model.ModelScopeRepo is { } repo => $"https://modelscope.cn/models/{repo}/resolve/master/{model.ModelScopePathPrefix}{file}",
        _ => null,
    };
}

/// <summary>The best sherpa-onnx models for dictation, by language.</summary>
public static class SpeechModels
{
    public const string XAsr = "zh_en_x_asr_punct_int8_2026_06_03";
    public const string Paraformer = "zh_paraformer_int8";
    public const string ParakeetLarge = "en_parakeet_tdt_0_6b_v2_int8";
    public const string ParakeetSmall = "en_parakeet_tdt_ctc_110m";
    public const string ConformerSmall = "en_nemo_conformer_ctc_small_int8";

    public static IReadOnlyList<SpeechModel> All { get; } =
    [
        new(XAsr, "X-ASR INT8", "Chinese + English", SpeechModelKind.ZipformerTransducer,
            "csukuangfj2/sherpa-onnx-x-asr-zipformer-transducer-zh-en-punct-int8-2026-06-03", null,
            [
                new("encoder-epoch-99-avg-1.int8.onnx", 161_744_450, "fe0198b52626f2a1012ebb6d6a7259c5137c4c964f3a524135e353f4687b5d14"),
                new("decoder-epoch-99-avg-1.onnx", 11_309_084, "a9fe7c320337e6f510809c028a8accf074d45f42aab852e2d29830babc41a3f9"),
                new("joiner-epoch-99-avg-1.int8.onnx", 2_581_422, "aedb7fa697b2ab43f20499826fff7c997eea7d67db77be97769aeeeb726e63b3"),
                new("tokens.txt", 58_806, "b818a60878b9aae978cbb8ad594acbd403d76d1af2e31ef4197c84e2dbdba27c"),
            ]),
        new(Paraformer, "Paraformer", "Mandarin", SpeechModelKind.Paraformer,
            "csukuangfj/sherpa-onnx-paraformer-bilingual-zh-en", null,
            [
                new("model.int8.onnx", 223_385_835, "9ada9127ca5b82320385ac12340eb8b05dee64fd45cf8cf593ec693826ec2fd7"),
                new("tokens.txt", 75_756, "59aba8873a2ed1e122c25fee421e25f283b63290efbde85c1f01a853d83cb6e6"),
            ]),
        new(ParakeetLarge, "Parakeet 0.6B v2", "English (accuracy)", SpeechModelKind.NemoTransducer,
            "csukuangfj/sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8", null,
            [
                new("encoder.int8.onnx", 652_282_309, "92a10bd9c23936ea0566c29f963bc57c2a5df4261b6a8921c39abea66557ca8b"),
                new("decoder.int8.onnx", 7_257_753, "4d097bae3bac5c96018d5293ba39f1b657296102b142affda40378f38b020f41"),
                new("joiner.int8.onnx", 1_739_080, "77a29f3e5ac7d37074e0af465391b80f314015d5b97f0f90c6c7767f1d56f428"),
                new("tokens.txt", 9_384, "ec182b70dd42113aff6c5372c75cac58c952443eb22322f57bbd7f53977d497d"),
            ]),
        new(ParakeetSmall, "Parakeet 110M", "English (fast)", SpeechModelKind.NemoCtc,
            "csukuangfj/sherpa-onnx-nemo-parakeet_tdt_ctc_110m-en-36000",
            "mariolux/sherpa-onnx-nemo-parakeet_tdt_ctc_110m-en-36000",
            [
                new("model.onnx", 458_161_021, "936806cf3dd0db5aba53f8c7410bb5632d7a8ad6b2c51009f5e4fc0890ec76bf"),
                new("tokens.txt", 9_953, "450e56bd2f036fe5b6aa821865838cc5aa9d8b0106134ce9a9ba0664abe6cd10"),
            ]),
        new(ConformerSmall, "NeMo Conformer CTC Small", "English (smallest)", SpeechModelKind.NemoCtc,
            "csukuangfj/sherpa-onnx-nemo-ctc-en-conformer-small", null,
            [
                new("model.int8.onnx", 46_419_854, "66cfde4ce0b6da9e1a4352e58f0c968f87da23070cf229c81ae0d520cddad2a2"),
                new("tokens.txt", 11_611, "1adce7866285e6a4aac6208b120d5b8e4302b7cae5f2ae541c343097773fd988"),
            ]),
    ];

    /// <summary>Where models are installed; settable so tests can use their own folder.</summary>
    public static string Root { get; set; } = AppPaths.SpeechModelsDirectory;

    public static SpeechModel Get(string key) => All.FirstOrDefault(m => m.Key == key) ?? All[0];

    /// <summary>Keep the legacy Conformer available only while it is selected.</summary>
    public static IEnumerable<SpeechModel> Choices(string selected) =>
        All.Where(m => m.Key != ConformerSmall || m.Key == selected);

    /// <summary>The catalog key for a saved choice, including the Python app's older keys.</summary>
    public static string Migrate(string key) =>
        All.Any(m => m.Key == key) ? key
        : key == "zh_zipformer_ctc_int8_2025_07_03" ? Paraformer
        : key == "en_parakeet_tdt_ctc_110m_int8" ? ParakeetSmall
        : key.StartsWith("en_", StringComparison.Ordinal) ? ParakeetLarge
        : XAsr;

    public static string Directory(SpeechModel model) => model.Kind == SpeechModelKind.Kokoro
        ? Path.Combine(AppPaths.ConfigDirectory, "models", "tts", model.Key)
        : Path.Combine(Root, model.Key);

    /// <summary>Every file is present at its expected size (hashes are checked when downloading).</summary>
    public static bool IsInstalled(SpeechModel model) =>
        model.Files.All(f => new FileInfo(Path.Combine(Directory(model), f.Name)) is { Exists: true } info && info.Length == f.Size);

    public static void Delete(SpeechModel model)
    {
        if (System.IO.Directory.Exists(Directory(model))) System.IO.Directory.Delete(Directory(model), recursive: true);
    }
}

/// <summary>Progress of a model download: bytes so far of the total, and which source is in use.</summary>
public sealed record SpeechDownloadProgress(long Downloaded, long Total, string Source)
{
    public double Fraction => Total > 0 ? Math.Clamp(Downloaded / (double)Total, 0, 1) : 0;
}

/// <summary>
/// Downloads a model's files into a staging folder, resuming partial files, checking each
/// file's SHA-256, and moving the finished model into place. A source that fails is
/// followed by the next one.
/// </summary>
public static class SpeechModelInstaller
{
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = true, ConnectTimeout = TimeSpan.FromSeconds(20) })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("LiveAI-model-downloader/1.0");
        return client;
    }

    public static async Task InstallAsync(SpeechModel model, string preferredSource,
        IProgress<SpeechDownloadProgress>? progress, CancellationToken cancel)
    {
        var target = SpeechModels.Directory(model);
        var staging = Path.Combine(Path.GetDirectoryName(target)!, $".{model.Key}.download");
        System.IO.Directory.CreateDirectory(staging);
        var started = Stopwatch.StartNew();
        long done = 0;
        foreach (var file in model.Files)
        {
            var path = Path.Combine(staging, file.Name);
            var cached = File.Exists(path) && new FileInfo(path).Length == file.Size && await HashAsync(path, cancel) == file.Sha256;
            if (cached || (model.Kind != SpeechModelKind.Kokoro && await CopyFromPythonAppAsync(model, file, path, cancel)))
                progress?.Report(new SpeechDownloadProgress(done + file.Size, model.Size, preferredSource));
            else
                await DownloadFileAsync(model, file, path, preferredSource, done, progress, cancel);
            done += file.Size;
        }

        await File.WriteAllTextAsync(Path.Combine(staging, "manifest.json"), JsonSerializer.Serialize(new
        {
            model = model.Key,
            files = model.Files.ToDictionary(f => f.Name, f => f.Sha256),
        }), cancel);
        SpeechModels.Delete(model);
        System.IO.Directory.Move(staging, target);
        Log.Info($"Installed speech model {model.Key} in {started.Elapsed.TotalSeconds:F0} s");
    }

    private static async Task DownloadFileAsync(SpeechModel model, SpeechModelFile file, string path, string preferredSource,
        long before, IProgress<SpeechDownloadProgress>? progress, CancellationToken cancel)
    {
        Exception? last = null;
        foreach (var source in SpeechModelSource.Order(preferredSource))
        {
            if (SpeechModelSource.Url(source, model, file.Name) is not { } url) continue;
            try
            {
                Log.Info($"Downloading {file.Name} of {model.Key} from {source}");
                progress?.Report(new SpeechDownloadProgress(before, model.Size, source));
                await DownloadAsync(url, path, file.Size, size => progress?.Report(new SpeechDownloadProgress(before + size, model.Size, source)), cancel);
                if (await HashAsync(path, cancel) == file.Sha256) return;
                File.Delete(path);
                last = new InvalidDataException($"{file.Name} from {source} failed its SHA-256 check");
                Log.Warning(last.Message);
            }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                          || (error is TaskCanceledException && !cancel.IsCancellationRequested))
            {
                last = error;
                Log.Warning($"Could not download {file.Name} from {source}: {error.Message}");
            }
        }
        throw new InvalidOperationException($"Could not download {file.Name}: {last?.Message}", last);
    }

    /// <summary>Download to <paramref name="path"/>, continuing a partial file when the server allows it.</summary>
    private static async Task DownloadAsync(string url, string path, long size, Action<long> progress, CancellationToken cancel)
    {
        var existing = File.Exists(path) ? new FileInfo(path).Length : 0;
        if (existing >= size) { File.Delete(path); existing = 0; }
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (existing > 0) request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(existing, null);
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel);
        response.EnsureSuccessStatusCode();
        var resume = existing > 0 && response.StatusCode == System.Net.HttpStatusCode.PartialContent;
        if (!resume) existing = 0;

        await using var input = await response.Content.ReadAsStreamAsync(cancel);
        await using var output = new FileStream(path, resume ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
        var buffer = new byte[1 << 16];
        var written = existing;
        var lastReport = Stopwatch.StartNew();
        int read;
        while ((read = await input.ReadAsync(buffer, cancel)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), cancel);
            written += read;
            if (written > size) throw new InvalidDataException("The download is larger than expected");
            if (lastReport.ElapsedMilliseconds >= 200) { progress(written); lastReport.Restart(); }
        }
        progress(written);
        if (written != size) throw new IOException($"The download ended early ({written} of {size} bytes)");
    }

    /// <summary>The Python app may already have the same file; copy it when its hash matches.</summary>
    private static async Task<bool> CopyFromPythonAppAsync(SpeechModel model, SpeechModelFile file, string path, CancellationToken cancel)
    {
        try
        {
            if (!System.IO.Directory.Exists(AppPaths.LegacySpeechModelsDirectory)) return false;
            foreach (var folder in System.IO.Directory.EnumerateDirectories(AppPaths.LegacySpeechModelsDirectory))
            {
                var candidate = Path.Combine(folder, file.Name);
                if (!File.Exists(candidate) || new FileInfo(candidate).Length != file.Size) continue;
                if (await HashAsync(candidate, cancel) != file.Sha256) continue;
                File.Copy(candidate, path, overwrite: true);
                Log.Info($"Copied {file.Name} of {model.Key} from the Python app's models");
                return true;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"Could not reuse the Python app's model files: {error.Message}");
        }
        return false;
    }

    private static async Task<string> HashAsync(string path, CancellationToken cancel)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancel));
    }
}

/// <summary>One model download at a time, with its state for the settings page. <see cref="Changed"/> fires on worker threads.</summary>
public sealed class SpeechModelDownload
{
    private CancellationTokenSource? _cancel;

    public event Action? Changed;

    public string? ModelKey { get; private set; }
    public SpeechDownloadProgress? Progress { get; private set; }
    public bool IsRunning => _cancel is not null;
    /// <summary>The last download's outcome for <see cref="ModelKey"/>: empty while running or after success.</summary>
    public string Error { get; private set; } = "";

    public void Start(SpeechModel model, string source, Action? installed = null)
    {
        if (IsRunning) return;
        var cancel = new CancellationTokenSource();
        _cancel = cancel;
        ModelKey = model.Key;
        Progress = new SpeechDownloadProgress(0, model.Size, source);
        Error = "";
        Changed?.Invoke();
        var progress = new Progress<SpeechDownloadProgress>(p => { Progress = p; Changed?.Invoke(); });
        Task.Run(async () =>
        {
            try
            {
                await SpeechModelInstaller.InstallAsync(model, source, progress, cancel.Token);
                installed?.Invoke();
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                Error = "Download cancelled";
            }
            catch (Exception error)
            {
                Log.Error($"Could not download speech model {model.Key}", error);
                Error = error.Message;
            }
            finally
            {
                _cancel = null;
                cancel.Dispose();
                Changed?.Invoke();
            }
        });
    }

    public void Cancel() => _cancel?.Cancel();
}
