using System.Runtime.CompilerServices;
using LiveAI.Core.Platform;
using LiveAI.Core.Voice;

namespace LiveAI.Tests;

public class LocalVoiceTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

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
