using System.Runtime.CompilerServices;
using SherpaOnnx;

namespace LiveAI.Core.Voice;

/// <summary>Local Mandarin and English speech with the multilingual Kokoro v1.1 model.</summary>
public sealed class KokoroSpeech : ISpeechSynthesizer, IDisposable
{
    public static int SpeakerCount => KokoroSpeaker.All.Count;
    public static SpeechModel Model { get; } = new("kokoro-int8-multi-lang-v1_1", "Kokoro INT8",
        "Chinese + English", SpeechModelKind.Kokoro, "csukuangfj/kokoro-int8-multi-lang-v1_1",
        "rymcu/sherpa-onnx-kokoro-int8-multi-lang-v1_1",
        [
            new("LICENSE", 11_358, "cfc7749b96f63bd31c3c42b5c471bf756814053e847c10f3eb003417bc523d30"),
            new("tokens.txt", 1_111, "931ab2df2400cd65d580a22402024c2347ced8ae9ea300e545144b1aacc48e14"),
            new("lexicon-us-en.txt", 5_956_885, "7daaab53a181be9885b853a8582bf1838186317e5dadacbcef9c426d6fa0da14"),
            new("lexicon-zh.txt", 2_120_131, "fea060803db3e59193987f1a3436f56917bda09f3b3595b6588e46ae60cebf93"),
            new("date-zh.fst", 59_154, "eb8aa079ae3cb81d8f4404992f39d61a0cb990947512b5b8d1e54d1f6980e718"),
            new("number-zh.fst", 64_482, "743f402181fcfebf76cc2f0546b71fa26476e626fbe4e460fb7b4c3a7a8bd5bd"),
            new("phone-zh.fst", 88_630, "1ac2b6fa56b1442320c4de7db08353bab8963a2b57f365eebcdd3a2d3562f8d7"),
            new("voices.bin", 53_790_720, "e64a5a581d8c2a350d848f51c3121657cd83aa07ed6109172177345874a7244c"),
            new("model.int8.onnx", 114_203_914, "05d793700b0b507f760c183c0e39bdd6a97b43d32fdc7bf7b54a5179f1b11222"),
        ], ModelScopePathPrefix: "kokoro-int8-multi-lang-v1_1/");

    private readonly SemaphoreSlim _gate = new(1, 1);
    private OfflineTts? _tts;
    private bool _disposed;
    public int Speaker { get; set; }
    public int SampleRate { get; private set; }
    public string Device => "sherpa-onnx · Kokoro (CPU)";
    public (bool Ok, string Message) Status() => SpeechModels.IsInstalled(Model)
        ? (true, Device) : (false, "Download Kokoro in Settings → Reading aloud first.");

    // Preload and synthesis can overlap when the first reply arrives during startup.
    private OfflineTts Load()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_tts is not null) return _tts;
        if (Status() is (false, var message)) throw new InvalidOperationException(message);
        string FilePath(string name) => Path.Combine(SpeechModels.Directory(Model), name);
        var config = new OfflineTtsConfig();
        config.Model.Provider = "cpu";
        config.Model.NumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
        config.Model.Kokoro.Model = FilePath("model.int8.onnx");
        config.Model.Kokoro.Tokens = FilePath("tokens.txt");
        config.Model.Kokoro.Voices = FilePath("voices.bin");
        config.Model.Kokoro.Lexicon = string.Join(",", FilePath("lexicon-us-en.txt"), FilePath("lexicon-zh.txt"));
        config.RuleFsts = string.Join(",", FilePath("phone-zh.fst"), FilePath("date-zh.fst"), FilePath("number-zh.fst"));
        try
        {
            _tts = new OfflineTts(config);
            SampleRate = _tts.SampleRate;
            return _tts;
        }
        catch (Exception error)
        {
            throw new InvalidOperationException($"Could not load Kokoro: {error.Message}", error);
        }
    }

    public async Task EnsureStartedAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { Load(); }
        finally { _gate.Release(); }
    }

    public async IAsyncEnumerable<float[]> SynthesizeAsync(string text, [EnumeratorCancellation] CancellationToken ct)
    {
        var cleaned = SpeechText.PrepareForTts(text);
        if (cleaned.Length == 0) yield break;
        float[] samples;
        await _gate.WaitAsync(ct);
        try
        {
            var tts = Load();
            ct.ThrowIfCancellationRequested();
            var audio = tts.Generate(cleaned, 1f, Speaker);
            try { samples = audio.Samples; }
            finally { audio.Dispose(); }
        }
        catch (Exception error) when (error is not (OperationCanceledException or InvalidOperationException))
        {
            throw new InvalidOperationException($"Kokoro: {error.Message}", error);
        }
        finally { _gate.Release(); }
        ct.ThrowIfCancellationRequested();
        yield return samples;
    }

    public void Dispose()
    {
        _gate.Wait();
        try
        {
            _disposed = true;
            _tts?.Dispose();
            _tts = null;
        }
        finally { _gate.Release(); }
    }
}
