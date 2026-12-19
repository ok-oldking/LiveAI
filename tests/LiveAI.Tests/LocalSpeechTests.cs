using LiveAI.Core.Configuration;
using LiveAI.Core.Voice;

namespace LiveAI.Tests;

public class LocalSpeechTests
{
    private static readonly string Cache = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", ".cache"));

    [Fact]
    public void EveryModelListsCheckedFilesAndAHuggingFaceRepo()
    {
        foreach (var model in SpeechModels.All)
        {
            Assert.False(string.IsNullOrEmpty(model.HuggingFaceRepo));
            Assert.Contains(model.Files, f => f.Name == "tokens.txt");
            Assert.All(model.Files, f => Assert.Matches("^[0-9a-f]{64}$", f.Sha256));
            Assert.All(model.Files, f => Assert.True(f.Size > 0));
        }
        Assert.Equal(SpeechModels.All.Count, SpeechModels.All.Select(m => m.Key).Distinct().Count());
    }

    [Fact]
    public void ModelScopeIsTheDefaultForChinese()
    {
        Assert.Equal(SpeechModelSource.ModelScope, SpeechModelSource.Default("zh"));
        Assert.Equal(SpeechModelSource.HuggingFace, SpeechModelSource.Default("en"));
    }

    [Fact]
    public void KokoroUsesAllDictationSourcesWithTheCorrectRepositoryLayout()
    {
        const string name = "kokoro-int8-multi-lang-v1_1";
        foreach (var file in KokoroSpeech.Model.Files)
        {
            Assert.Equal($"https://modelscope.cn/models/rymcu/sherpa-onnx-{name}/resolve/master/{name}/{file.Name}",
                SpeechModelSource.Url(SpeechModelSource.ModelScope, KokoroSpeech.Model, file.Name));
            Assert.Equal($"https://hf-mirror.com/csukuangfj/{name}/resolve/main/{file.Name}",
                SpeechModelSource.Url(SpeechModelSource.HuggingFaceMirror, KokoroSpeech.Model, file.Name));
            Assert.Equal($"https://huggingface.co/csukuangfj/{name}/resolve/main/{file.Name}",
                SpeechModelSource.Url(SpeechModelSource.HuggingFace, KokoroSpeech.Model, file.Name));
        }
    }

    [Fact]
    public void FallsBackToAnotherSourceWhenOneLacksTheModel()
    {
        var parakeet = SpeechModels.Get(SpeechModels.ParakeetLarge);
        Assert.Null(SpeechModelSource.Url(SpeechModelSource.ModelScope, parakeet, "tokens.txt"));
        Assert.Equal([SpeechModelSource.ModelScope, SpeechModelSource.HuggingFaceMirror, SpeechModelSource.HuggingFace],
            SpeechModelSource.Order(SpeechModelSource.ModelScope));
        Assert.Equal("https://hf-mirror.com/csukuangfj/sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8/resolve/main/tokens.txt",
            SpeechModelSource.Url(SpeechModelSource.HuggingFaceMirror, parakeet, "tokens.txt"));
        var fastEnglish = SpeechModels.Get(SpeechModels.ParakeetSmall);
        Assert.Equal($"https://modelscope.cn/models/{fastEnglish.ModelScopeRepo}/resolve/master/tokens.txt",
            SpeechModelSource.Url(SpeechModelSource.ModelScope, fastEnglish, "tokens.txt"));
    }

    [Fact]
    public void OlderSpeechModelChoicesMapToAListedModel()
    {
        var settings = new AppSettings { SttModel = "en_parakeet_tdt_ctc_110m_int8", SttDownloadSource = "nowhere" };
        settings.Normalize();
        Assert.Equal(SpeechModels.ParakeetSmall, settings.SttModel);
        Assert.Equal("", settings.SttDownloadSource);

        Assert.Equal(SpeechModels.ParakeetLarge, SpeechModels.Migrate("en_moonshine_tiny_int8"));
        Assert.Equal(SpeechModels.Paraformer, SpeechModels.Migrate("zh_zipformer_ctc_int8_2025_07_03"));
        Assert.Equal(SpeechModels.Paraformer, SpeechModels.Migrate("zh_paraformer_int8"));
    }

    [Fact]
    public void PickerShowsFourModelsAndPreservesAnExistingConformerSelection()
    {
        string[] choices = [SpeechModels.XAsr, SpeechModels.Paraformer, SpeechModels.ParakeetLarge, SpeechModels.ParakeetSmall];
        foreach (var selected in choices)
            Assert.Equal(choices, SpeechModels.Choices(selected).Select(m => m.Key));
        Assert.Equal(choices.Append(SpeechModels.ConformerSmall), SpeechModels.Choices(SpeechModels.ConformerSmall).Select(m => m.Key));
    }

    [Fact]
    public void XAsrIsTheDefaultAndReplacesSavedSenseVoiceSelections()
    {
        Assert.Equal(SpeechModels.XAsr, new AppSettings().SttModel);
        var settings = new AppSettings { SttModel = "zh_sense_voice_small_int8" };
        settings.Normalize();
        Assert.Equal(SpeechModels.XAsr, settings.SttModel);
        var model = SpeechModels.Get(settings.SttModel);
        Assert.Equal(SpeechModelKind.ZipformerTransducer, model.Kind);
        Assert.Equal("encoder-epoch-99-avg-1.int8.onnx", model.ModelFile("encoder"));
        Assert.Equal("decoder-epoch-99-avg-1.onnx", model.ModelFile("decoder"));
        Assert.Equal("joiner-epoch-99-avg-1.int8.onnx", model.ModelFile("joiner"));
    }

    /// <summary>Runs with models in .cache\models and samples in .cache\speech-samples.</summary>
    [Theory]
    [InlineData(SpeechModels.XAsr, "zh.wav")]
    [InlineData(SpeechModels.XAsr, "en.wav")]
    [InlineData(SpeechModels.ConformerSmall, "en.wav")]
    [InlineData(SpeechModels.ParakeetSmall, "en.wav")]
    [InlineData(SpeechModels.ParakeetLarge, "en.wav")]
    [InlineData(SpeechModels.Paraformer, "zh.wav")]
    public void RecognizesSpeech(string model, string sample)
    {
        var samplePath = Path.Combine(Cache, "speech-samples", sample);
        SpeechModels.Root = Path.Combine(Cache, "models");
        if (!File.Exists(samplePath) || !SpeechModels.IsInstalled(SpeechModels.Get(model))) return;

        using var recognizer = new LocalSpeechRecognizer();
        var text = recognizer.Transcribe(model, ReadWav(samplePath));
        File.AppendAllText(Path.Combine(Cache, "speech-results.txt"), $"{model} {sample}: {text}\n");
        Assert.True(text.Count(char.IsLetterOrDigit) >= 5, $"Recognized only '{text}'");
    }

    /// <summary>Set LIVEAI_DOWNLOAD_TEST to a source key (and LIVEAI_DOWNLOAD_MODEL to a model key, default the smallest) to download it into .cache\models.</summary>
    [Fact]
    public async Task DownloadsAndChecksAModel()
    {
        if (Environment.GetEnvironmentVariable("LIVEAI_DOWNLOAD_TEST") is not { Length: > 0 } source) return;
        SpeechModels.Root = Path.Combine(Cache, "models");
        var model = SpeechModels.Get(Environment.GetEnvironmentVariable("LIVEAI_DOWNLOAD_MODEL") is { Length: > 0 } key ? key : SpeechModels.ConformerSmall);
        SpeechModels.Delete(model);
        var reports = new List<SpeechDownloadProgress>();
        await SpeechModelInstaller.InstallAsync(model, source, new SyncProgress(reports.Add), CancellationToken.None);
        Assert.True(SpeechModels.IsInstalled(model));
        Assert.Equal(model.Size, reports[^1].Downloaded);
        Assert.True(File.Exists(Path.Combine(SpeechModels.Directory(model), "manifest.json")));
    }

    private sealed class SyncProgress(Action<SpeechDownloadProgress> report) : IProgress<SpeechDownloadProgress>
    {
        public void Report(SpeechDownloadProgress value) => report(value);
    }

    /// <summary>16-bit PCM WAV at 16 kHz, mono.</summary>
    private static float[] ReadWav(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var offset = 12;
        while (offset + 8 <= bytes.Length)
        {
            var id = System.Text.Encoding.ASCII.GetString(bytes, offset, 4);
            var size = BitConverter.ToInt32(bytes, offset + 4);
            if (id == "data")
            {
                var samples = new float[size / 2];
                for (var i = 0; i < samples.Length; i++) samples[i] = BitConverter.ToInt16(bytes, offset + 8 + i * 2) / 32768f;
                return samples;
            }
            offset += 8 + size;
        }
        throw new InvalidDataException("No data chunk");
    }
}
