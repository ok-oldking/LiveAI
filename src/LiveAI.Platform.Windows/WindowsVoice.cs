using System.Runtime.CompilerServices;
using LiveAI.Core.Diagnostics;
using LiveAI.Core.Voice;
using Windows.Media.SpeechSynthesis;

namespace LiveAI.Platform.Windows;

/// <summary>Render installed Windows voices into the same playback stream as the other readers.</summary>
internal sealed class WindowsVoice(VoiceInformation voice) : ISystemVoice
{
    public static IReadOnlyList<ISystemVoice> Installed()
    {
        try
        {
            using var probe = new SpeechSynthesizer();
            var defaultId = probe.Voice.Id;
            return SpeechSynthesizer.AllVoices.OrderByDescending(v => v.Id == defaultId)
                .Select(v => new WindowsVoice(v)).ToArray();
        }
        catch (Exception error)
        {
            // Windows editions without the speech components can fail even during enumeration.
            Log.Warning($"Windows speech synthesis unavailable: {error.Message}");
            return [];
        }
    }

    public string Id { get; } = voice.Id;
    public string Language { get; } = voice.Language;
    public string Device { get; } = voice.DisplayName;
    public int SampleRate { get; private set; }
    public (bool Ok, string Message) Status() => (true, Device);
    public Task EnsureStartedAsync(CancellationToken ct) => Task.CompletedTask;

    public async IAsyncEnumerable<float[]> SynthesizeAsync(string text, [EnumeratorCancellation] CancellationToken ct)
    {
        var cleaned = SpeechText.PrepareForTts(text);
        if (cleaned.Length == 0) yield break;
        float[] samples;
        try
        {
            ct.ThrowIfCancellationRequested();
            using var synthesizer = new SpeechSynthesizer { Voice = voice };
            using var wav = await synthesizer.SynthesizeTextToStreamAsync(cleaned).AsTask(ct);
            using var input = wav.AsStreamForRead();
            using var buffer = new MemoryStream();
            await input.CopyToAsync(buffer, ct);
            (samples, SampleRate) = Wav.Decode(buffer.ToArray());
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new InvalidOperationException($"{Device}: {error.Message}", error);
        }
        yield return samples;
    }
}
