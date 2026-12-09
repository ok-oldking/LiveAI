using System.Diagnostics;
using LiveAI.Core.Diagnostics;
using LiveAI.Core.Platform;
using SherpaOnnx;

namespace LiveAI.Core.Voice;

/// <summary>Turns 16 kHz mono samples into text with a downloaded sherpa-onnx model; one recognizer per model, kept loaded.</summary>
public sealed class LocalSpeechRecognizer : IDisposable
{
    private readonly object _lock = new();
    private readonly Dictionary<(string Key, string Language), OfflineRecognizer> _recognizers = [];

    /// <summary>Load a model ahead of time, so the first dictation does not wait for it.</summary>
    public void Preload(string modelKey, string language)
    {
        var model = SpeechModels.Get(modelKey);
        if (!SpeechModels.IsInstalled(model)) return;
        try { Recognizer(model, language); }
        catch (Exception error) { Log.Error("Could not load the speech recognition model", error); }
    }

    /// <summary>Release a model's recognizers, before it is deleted or downloaded again.</summary>
    public void Unload(string modelKey)
    {
        lock (_lock)
        {
            foreach (var key in _recognizers.Keys.Where(k => k.Key == modelKey).ToList())
            {
                _recognizers[key].Dispose();
                _recognizers.Remove(key);
            }
        }
    }

    public string Transcribe(string modelKey, string language, float[] samples)
    {
        var model = SpeechModels.Get(modelKey);
        lock (_lock)
        {
            var recognizer = Recognizer(model, language);
            using var stream = recognizer.CreateStream();
            stream.AcceptWaveform(16_000, samples);
            recognizer.Decode(stream);
            return stream.Result.Text.Trim();
        }
    }

    private OfflineRecognizer Recognizer(SpeechModel model, string language)
    {
        var senseVoice = model.Kind == SpeechModelKind.SenseVoice;
        language = senseVoice ? language is "zh" or "en" ? language : "auto" : "";
        lock (_lock)
        {
            if (_recognizers.TryGetValue((model.Key, language), out var cached)) return cached;
            if (!SpeechModels.IsInstalled(model))
                throw new FileNotFoundException($"The speech model {model.Label} has not been downloaded");
            var started = Stopwatch.StartNew();
            var folder = SpeechModels.Directory(model);
            string File(string name) => Path.Combine(folder, model.ModelFile(name));
            var config = new OfflineRecognizerConfig();
            config.FeatConfig.SampleRate = 16_000;
            config.FeatConfig.FeatureDim = 80;
            config.ModelConfig.Tokens = File("tokens.txt");
            config.ModelConfig.NumThreads = Math.Clamp(Environment.ProcessorCount, 1, 4);
            config.ModelConfig.Provider = "cpu";
            config.ModelConfig.Debug = 0;
            switch (model.Kind)
            {
                case SpeechModelKind.SenseVoice:
                    config.ModelConfig.SenseVoice.Model = File(".onnx");
                    config.ModelConfig.SenseVoice.Language = language;
                    config.ModelConfig.SenseVoice.UseInverseTextNormalization = 1;
                    break;
                case SpeechModelKind.ZipformerCtc:
                    config.ModelConfig.ZipformerCtc.Model = File(".onnx");
                    break;
                case SpeechModelKind.NemoCtc:
                    config.ModelConfig.NeMoCtc.Model = File(".onnx");
                    break;
                case SpeechModelKind.NemoTransducer:
                    config.ModelConfig.Transducer.Encoder = File("encoder.int8.onnx");
                    config.ModelConfig.Transducer.Decoder = File("decoder.int8.onnx");
                    config.ModelConfig.Transducer.Joiner = File("joiner.int8.onnx");
                    config.ModelConfig.ModelType = "nemo_transducer";
                    break;
            }
            config.DecodingMethod = "greedy_search";
            var recognizer = new OfflineRecognizer(config);
            _recognizers[(model.Key, language)] = recognizer;
            Log.Info($"Loaded speech model {model.Key} language={(language.Length > 0 ? language : "-")} in {started.ElapsedMilliseconds} ms");
            return recognizer;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var recognizer in _recognizers.Values) recognizer.Dispose();
            _recognizers.Clear();
        }
    }
}

/// <summary>
/// Hold-to-talk on this PC: record the microphone until stopped, then recognize the speech
/// locally. Events are raised on worker threads.
/// </summary>
public sealed class LocalDictation
{
    /// <summary>A little audio after the key is released, so the last word is not cut off.</summary>
    private static readonly TimeSpan ReleaseTail = TimeSpan.FromMilliseconds(250);

    private readonly IMicrophone _microphone;
    private readonly LocalSpeechRecognizer _recognizer;
    private IMicrophoneRecording? _recording;
    private int _session;

    public LocalDictation(IMicrophone microphone, LocalSpeechRecognizer recognizer)
    {
        _microphone = microphone;
        _recognizer = recognizer;
    }

    public event Action<bool, string>? Started;            // success, message
    public event Action<bool, string, string>? Finished;   // success, text, message

    public IReadOnlyList<string> InputDevices()
    {
        try { return _microphone.InputDevices(); }
        catch (Exception error) { Log.Error("Could not list microphones", error); return []; }
    }

    public void Preload(string modelKey, string language) =>
        Task.Run(() => _recognizer.Preload(modelKey, language));

    public void Unload(string modelKey) => _recognizer.Unload(modelKey);

    public void Start(string modelKey, string language, string deviceName)
    {
        var session = Interlocked.Increment(ref _session);
        Task.Run(() =>
        {
            try
            {
                var model = SpeechModels.Get(modelKey);
                if (!SpeechModels.IsInstalled(model))
                {
                    Started?.Invoke(false, "Download the speech model in Settings, Recording first");
                    return;
                }
                var recording = _microphone.Start(deviceName);
                if (session != Volatile.Read(ref _session)) { recording.Dispose(); return; }
                _recording = recording;
                Log.Info($"Local microphone ready model={model.Key} device={recording.DeviceName}");
                Started?.Invoke(true, "The microphone is listening");
            }
            catch (Exception error)
            {
                Log.Error("Could not start the microphone", error);
                Started?.Invoke(false, $"Could not start the microphone: {error.Message}");
            }
        });
    }

    /// <summary>Stop recording; recognize what was said unless <paramref name="cancel"/>.</summary>
    public void Stop(string modelKey, string language, bool cancel)
    {
        Interlocked.Increment(ref _session);
        var recording = Interlocked.Exchange(ref _recording, null);
        if (recording is null)
        {
            if (cancel) Finished?.Invoke(true, "", "Dictation cancelled");
            return;
        }
        Task.Run(async () =>
        {
            try
            {
                if (!cancel) await Task.Delay(ReleaseTail);
                var samples = recording.Stop();
                var peak = recording.Peak;
                recording.Dispose();
                if (cancel) { Finished?.Invoke(true, "", "Dictation cancelled"); return; }
                if (samples.Length == 0) { Finished?.Invoke(false, "", "The microphone captured no audio"); return; }
                var started = Stopwatch.StartNew();
                var text = _recognizer.Transcribe(modelKey, language, samples);
                Log.Info($"Local dictation finished model={modelKey} chars={text.Length} peak={peak:F4} " +
                         $"duration_s={samples.Length / 16_000.0:F1} latency_ms={started.ElapsedMilliseconds}");
                Finished?.Invoke(true, text, peak < 0.001f ? "The microphone was silent" : "Recognized");
            }
            catch (Exception error)
            {
                Log.Error("Local dictation failed", error);
                Finished?.Invoke(false, "", $"Speech recognition failed: {error.Message}");
            }
        });
    }
}
