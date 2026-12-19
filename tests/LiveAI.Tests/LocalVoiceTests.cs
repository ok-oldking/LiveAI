using System.Net.Sockets;
using System.Runtime.CompilerServices;
using LiveAI.Core.Chat;
using LiveAI.Core.Configuration;
using LiveAI.Core.Platform;
using LiveAI.Core.Voice;

namespace LiveAI.Tests;

public class LocalVoiceTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public void DefaultReaderUsesWindowsWhenAvailableAndFallsBackWithoutOverwritingThePreference()
    {
        var settings = new AppSettings();
        Assert.Equal("windows", settings.EffectivePlayingBackend(true));
        Assert.Equal("web", settings.EffectivePlayingBackend(false));
        Assert.Equal("windows", settings.PlayingBackend);
        settings.PlayingBackend = "unknown";
        settings.Normalize();
        Assert.Equal("windows", settings.PlayingBackend);
    }

    [Theory]
    [InlineData("web")]
    [InlineData("audiocpp")]
    [InlineData("sherpa")]
    public void ExplicitReaderChoiceSurvivesWindowsVoiceDetection(string backend)
    {
        var settings = new AppSettings { PlayingBackend = backend, KokoroSpeaker = KokoroSpeech.SpeakerCount };
        settings.Normalize();
        Assert.Equal(backend, settings.EffectivePlayingBackend(true));
        Assert.Equal(backend, settings.EffectivePlayingBackend(false));
        Assert.Equal(0, settings.KokoroSpeaker);
    }

    [Fact]
    public void KokoroVoiceNamesPreserveTheModelsSpeakerOrder()
    {
        var speakers = KokoroSpeaker.All;
        Assert.Equal(103, speakers.Count);
        Assert.Equal(103, speakers.Select(s => s.Name).Distinct().Count());
        Assert.Equal(103, speakers.Select(s => s.ChineseName ?? s.Name).Distinct().Count());
        Assert.Equal(["Maple", "Sol", "Vale"], speakers.Take(3).Select(s => s.Name));
        Assert.Equal("American English", speakers[0].Language);
        Assert.Equal("British English", speakers[2].Language);
        Assert.All(speakers.Take(58), s => Assert.True(s.IsFemale));
        Assert.All(speakers.Skip(58), s => Assert.False(s.IsFemale));
        Assert.All(speakers.Skip(3), s =>
        {
            Assert.Equal("Mandarin", s.Language);
            Assert.False(string.IsNullOrWhiteSpace(s.ChineseName));
        });
        Assert.Equal("zf_001", speakers[3].Code);
        Assert.Equal("zf_099", speakers[57].Code);
        Assert.Equal("zm_009", speakers[58].Code);
        Assert.Equal("zm_055", speakers[81].Code);
        Assert.Equal("zm_100", speakers[102].Code);
    }

    [Fact]
    public void KokoroIsSeparateFromDictationModels()
    {
        var model = KokoroSpeech.Model;
        Assert.DoesNotContain(model, SpeechModels.Choices(model.Key));
        Assert.EndsWith(Path.Combine("models", "tts", model.Key), SpeechModels.Directory(model));
        Assert.Equal("168 MiB", model.SizeLabel);
        Assert.Contains(model.Files, file => file.Name == "voices.bin");
        Assert.All(model.Files, file => Assert.Matches("^[0-9a-f]{64}$", file.Sha256));
    }

    [Fact]
    public void AudioCppRetriesAStreamResetOnlyOnceBeforeTheFirstChunk()
    {
        var reset = new IOException("Connection lost", new SocketException((int)SocketError.ConnectionReset));
        Assert.True(AudioCppSpeechServer.ShouldRetry(reset, 0, false, default));
        Assert.False(AudioCppSpeechServer.ShouldRetry(reset, 1, false, default));
        Assert.False(AudioCppSpeechServer.ShouldRetry(reset, 0, true, default));
        Assert.False(AudioCppSpeechServer.ShouldRetry(reset, 0, false, new CancellationToken(canceled: true)));
    }

    [Fact]
    public void AudioCppRetriesGpuFailuresAndTruncatedResponsesButNotFileErrors()
    {
        var truncated = new HttpIOException(HttpRequestError.ResponseEnded, "Premature end of audio");
        Assert.True(AudioCppSpeechServer.ShouldRetry(truncated, 0, false, default));
        Assert.True(AudioCppSpeechServer.ShouldRetry(new HttpRequestException("Read failed", truncated), 0, false, default));
        Assert.True(AudioCppSpeechServer.ShouldRetry(new GpuFailureException("CUDA error"), 0, false, default));
        Assert.False(AudioCppSpeechServer.ShouldRetry(new FileNotFoundException(), 0, false, default));
    }

    private sealed class Synthesizer : ISpeechSynthesizer
    {
        public int SampleRate => 24000;
        public string Device => "Test";
        public (bool Ok, string Message) Status() => (true, "");
        public Task EnsureStartedAsync(CancellationToken ct) => Task.CompletedTask;
        public readonly List<string> Sentences = [];
        public readonly TaskCompletionSource Continue = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async IAsyncEnumerable<float[]> SynthesizeAsync(string text, [EnumeratorCancellation] CancellationToken ct)
        {
            Sentences.Add(text);
            yield return [0.1f];
            await Continue.Task.WaitAsync(ct);
            yield return [0.2f];
        }
    }

    private sealed class Output : IAudioOutput, IAudioStream
    {
        public int SampleRate { get; private set; }
        public double BufferedSeconds => 0;
        public double PlayedSeconds => Samples.Count / (double)SampleRate;
        public int Opens { get; private set; }
        public readonly List<float> Samples = [];
        public readonly TaskCompletionSource FirstChunk = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Aborted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IAudioStream Open(int sampleRate) { SampleRate = sampleRate; Opens++; return this; }
        public void Write(ReadOnlySpan<float> samples) { Samples.AddRange(samples); FirstChunk.TrySetResult(); }
        public Task DrainAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public void Abort() => Aborted.TrySetResult();
        public void Dispose() { }
    }

    [Fact]
    public async Task ChangingReaderDropsQueuedSpeechAndReusesPlaybackEvents()
    {
        var original = new Synthesizer();
        var replacement = new Synthesizer();
        var output = new Output();
        using var voice = new LocalVoice(original, output);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        voice.Completed += (ok, _) => { if (ok) done.TrySetResult(true); };
        voice.Update("First. Second.", final: true);
        await output.FirstChunk.Task.WaitAsync(Timeout);
        voice.SetSynthesizer(original);
        Assert.True(voice.IsPlaying);
        voice.SetSynthesizer(replacement);
        await output.Aborted.Task.WaitAsync(Timeout);
        Assert.False(voice.IsPlaying);
        replacement.Continue.SetResult();
        voice.Announce("New voice.");
        await done.Task.WaitAsync(Timeout);
        voice.SetSynthesizer(null);
        voice.Update("Web only.", final: true);
        Assert.False(voice.IsPlaying);
        Assert.Equal(["First."], original.Sentences);
        Assert.Equal(["New voice."], replacement.Sentences);
    }

    [Fact]
    public async Task WritesFirstChunkBeforeSentenceOrReplyFinishes()
    {
        var synth = new Synthesizer();
        var output = new Output();
        using var voice = new LocalVoice(synth, output);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        voice.Completed += (ok, _) => done.TrySetResult(ok);
        voice.Update("First. Still", final: false);
        await output.FirstChunk.Task.WaitAsync(Timeout);
        Assert.Equal([0.1f], output.Samples);
        Assert.Equal(["First."], synth.Sentences);
        voice.Update("First. Still writing", final: false);
        voice.Update("First. Still writing", final: true);
        synth.Continue.SetResult();
        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Equal(["First.", "Still writing"], synth.Sentences);
        Assert.Equal([0.1f, 0.2f, 0.1f, 0.2f], output.Samples);
        Assert.Equal(1, output.Opens);
    }

    [Fact]
    public async Task CodexSpeaksProseOnceAcrossDeltasMessageCompletionAndTurnCompletion()
    {
        var synth = new Synthesizer();
        var output = new Output();
        using var voice = new LocalVoice(synth, output);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        voice.Completed += (ok, _) => done.TrySetResult(ok);
        var reply = new CodexReply(voice.Update);
        const string markdown = "**Checking.**\n\nName. | Value?\n:--- | ---:\nFirst! | 3.5\n\n"
                                + "```text\n/target Lorekeeper Lydros\n\nAnother line.\n```\n\n"
                                + "**See [docs.](https://example.org)\nOpen file.txt.**\n\n"
                                + "| 名称。 | 数量 |\n| --- | --- |\n| 苹果。 | 3 |\n\nDone. Done. Last line";
        for (var i = 1; i <= markdown.Length; i++)
            reply.Update(markdown[..i], streaming: true);
        await output.FirstChunk.Task.WaitAsync(Timeout);
        Assert.Equal(["Checking."], synth.Sentences);
        var display = reply.Update(markdown, streaming: false);
        Assert.Contains("苹果", display.Text);
        Assert.Contains("<table>", display.Html);
        Assert.Contains("/target Lorekeeper Lydros", display.Text);
        Assert.Contains("<pre><code class=\"language-text\">", display.Html);
        reply.Finish();
        synth.Continue.SetResult();
        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Equal(["Checking.", "See docs.", "Open file.txt.", "Done.", "Done.", "Last line"], synth.Sentences);
    }

    [Theory]
    [InlineData("| First! | Second. |\r\n| --- | --- |\r\n| A. | B. |")]
    [InlineData("```text\n/target Lorekeeper Lydros\n```")]
    [InlineData("```\nUnfinished.\n\nStill code.")]
    [InlineData("    Indented code.")]
    public async Task CodexTableOrCodeOnlyReplyFinishesWithoutOpeningAudio(string markdown)
    {
        var synth = new Synthesizer();
        var output = new Output();
        using var voice = new LocalVoice(synth, output);
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        voice.Completed += (ok, _) => done.TrySetResult(ok);
        synth.Continue.SetResult();
        var reply = new CodexReply(voice.Update);
        for (var i = 1; i <= markdown.Length; i++)
            reply.Update(markdown[..i], streaming: true);
        reply.Finish();
        Assert.True(await done.Task.WaitAsync(Timeout));
        Assert.Empty(synth.Sentences);
        Assert.Equal(0, output.Opens);
    }

    [Fact]
    public async Task StopAbortsStreamingAudioAndDropsQueuedSentences()
    {
        var synth = new Synthesizer();
        var output = new Output();
        using var voice = new LocalVoice(synth, output);
        voice.Update("First. Second.", final: false);
        await output.FirstChunk.Task.WaitAsync(Timeout);
        voice.Stop();
        await output.Aborted.Task.WaitAsync(Timeout);
        Assert.Equal(["First."], synth.Sentences);
        Assert.Equal([0.1f], output.Samples);
        Assert.False(voice.IsPlaying);
    }
}
