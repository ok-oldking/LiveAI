using System.Threading.Channels;
using LiveAI.Core.Diagnostics;
using LiveAI.Core.Platform;

namespace LiveAI.Core.Voice;

public interface ISpeechSynthesizer
{
    int SampleRate { get; }
    string Device { get; }
    (bool Ok, string Message) Status();
    Task EnsureStartedAsync(CancellationToken ct);
    IAsyncEnumerable<float[]> SynthesizeAsync(string text, CancellationToken ct);
}

public interface ISystemVoice : ISpeechSynthesizer
{
    string Id { get; }
    string Language { get; }
}

/// <summary>
/// Reads a reply aloud while it is still being written: finished sentences are queued as they
/// appear and audio chunks go straight to the same buffered playback stream.
/// </summary>
public sealed class LocalVoice : IDisposable
{
    private ISpeechSynthesizer? _server;
    private readonly IAudioOutput _output;
    private readonly object _gate = new();

    private Session? _session;
    private CancellationTokenSource? _preload;

    public event Action<string>? Started;                 // status message
    public event Action<string, double>? Progress;         // full text, fraction
    public event Action<bool, string>? Completed;         // success, message

    public LocalVoice(ISpeechSynthesizer? server, IAudioOutput output)
    {
        _server = server;
        _output = output;
    }

    public bool IsPlaying { get { lock (_gate) return _session is { Finished: false }; } }

    public void SetSynthesizer(ISpeechSynthesizer? server)
    {
        bool stopped;
        lock (_gate)
        {
            if (_server == server) return;
            stopped = _session is { Finished: false };
            _session?.Stop();
            _session = null;
            _preload?.Cancel();
            _preload?.Dispose();
            _preload = null;
            _server = server;
        }
        if (stopped) Completed?.Invoke(false, "Stopped");
    }

    /// <summary>Warm the model in the background so the first reply speaks sooner.</summary>
    public void Preload()
    {
        lock (_gate)
        {
            if (_server is not { } server) return;
            var ct = (_preload ??= new()).Token;
            _ = Task.Run(() => PreloadAsync(server, ct), ct);
        }
    }

    private static async Task PreloadAsync(ISpeechSynthesizer server, CancellationToken ct)
    {
        try
        {
            if (server.Status().Ok) await server.EnsureStartedAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException or IOException or HttpRequestException)
        {
            Log.Warning($"Voice preload skipped: {error.Message}");
        }
    }

    /// <summary>Forget the previous reply; the next update starts a new one.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            _session?.Stop();
            _session = null;
        }
    }

    /// <summary>Stop speaking at once.</summary>
    public void Stop() => Reset();

    /// <summary>Speak a short status line, such as an error, before or instead of a reply.</summary>
    public void Announce(string message)
    {
        lock (_gate)
        {
            if (_server is null) return;
            if (_session is { Finished: false } session) session.Enqueue(message);
            else
            {
                _session = new Session(this, _server, message);
                _session.Enqueue(message);
                _session.Close();
            }
        }
    }

    /// <summary>The reply so far. Shorter temporary snapshots are ignored; final closes the queue.</summary>
    public void Update(string text, bool final)
    {
        text = text.Trim();
        lock (_gate)
        {
            if (_server is null) return;
            _session ??= new Session(this, _server, text);
            _session.Update(text, final);
        }
    }

    public void Dispose() => SetSynthesizer(null);

    private sealed class Session
    {
        private readonly LocalVoice _owner;
        private readonly ISpeechSynthesizer _server;
        private readonly Channel<string> _sentences = Channel.CreateUnbounded<string>();
        private readonly CancellationTokenSource _cancel = new();
        private readonly Dictionary<string, int> _seen = new();
        private string _longest = "";
        private string _tentativeKey = "";
        private string _fullText;
        private int _spokenCharacters;
        private bool _closed;

        public bool Finished { get; private set; }

        public Session(LocalVoice owner, ISpeechSynthesizer server, string text)
        {
            _owner = owner;
            _server = server;
            _fullText = text;
            _ = Task.Run(RunAsync);
        }

        public void Enqueue(string sentence) => _sentences.Writer.TryWrite(sentence);

        public void Close()
        {
            _closed = true;
            _sentences.Writer.TryComplete();
        }

        public void Stop()
        {
            _cancel.Cancel();
            Close();
        }

        public void Update(string text, bool final)
        {
            if (_closed) return;
            if (text.Length == 0) { if (final) Close(); return; }
            if (!final && text.Length < _longest.Length) return;
            // A token inside an unfinished sentence cannot queue any new speech. Recheck the
            // previous character too, since a trailing decimal point may now end a sentence.
            var unchangedSentences = !final && text.StartsWith(_longest, StringComparison.Ordinal)
                && text.AsSpan(Math.Max(0, _longest.Length - 1)).IndexOfAny(".!?。！？\n") < 0;
            _longest = text;
            _fullText = text;
            if (unchangedSentences) return;
            var (sentences, consumed) = SpeechText.CompletedSentences(text, final);
            // Count occurrences across revisions instead of re-queuing whenever an earlier
            // sentence changes; a repeated sentence still gets its own occurrence.
            var occurrences = new Dictionary<string, int>();
            foreach (var sentence in sentences)
            {
                var key = SpeechText.Key(sentence);
                occurrences[key] = occurrences.GetValueOrDefault(key) + 1;
                if (occurrences[key] <= _seen.GetValueOrDefault(key)) continue;
                // A snapshot can end inside closing punctuation ("Ready?" before the quote);
                // that sentence was queued already, so its completed form is not read again.
                if (_tentativeKey.Length > 0 && _seen.GetValueOrDefault(_tentativeKey) > 0
                    && key.Length > _tentativeKey.Length && key.StartsWith(_tentativeKey, StringComparison.Ordinal)
                    && key[_tentativeKey.Length..].All(c => SpeechText.SentenceClosingCharacters.Contains(c)))
                {
                    _seen[_tentativeKey]--;
                    _seen[key] = _seen.GetValueOrDefault(key) + 1;
                    _tentativeKey = "";
                    continue;
                }
                _seen[key] = _seen.GetValueOrDefault(key) + 1;
                Enqueue(sentence);
            }
            _tentativeKey = sentences.Count > 0 && !final && consumed == text.Length ? SpeechText.Key(sentences[^1]) : "";
            if (final) Close();
        }

        private async Task RunAsync()
        {
            var ct = _cancel.Token;
            var reader = _sentences.Reader;
            IAudioStream? stream = null;
            // Seconds of audio written and characters they cover, to report progress by playback.
            var marks = new List<(double Seconds, int Characters)>();
            double writtenSeconds = 0;
            using var progressStop = new CancellationTokenSource();
            Task? progressLoop = null;
            (bool Success, string Message) result = (false, "Playback stopped");

            try
            {
                await foreach (var sentence in reader.ReadAllAsync(ct))
                {
                    ct.ThrowIfCancellationRequested();
                    await foreach (var chunk in _server.SynthesizeAsync(sentence, ct))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (chunk.Length == 0) continue;
                        if (stream is null)
                        {
                            stream = _owner._output.Open(_server.SampleRate);
                            _owner.Started?.Invoke($"Playing with {_server.Device}…");
                            var playing = stream;
                            progressLoop = Task.Run(async () =>
                            {
                                while (!progressStop.IsCancellationRequested)
                                {
                                    await Task.Delay(120, CancellationToken.None);
                                    // Never report progress after the session has stopped.
                                    if (progressStop.IsCancellationRequested) break;
                                    int characters;
                                    lock (marks)
                                    {
                                        var played = playing.PlayedSeconds;
                                        characters = marks.LastOrDefault(m => m.Seconds <= played).Characters;
                                    }
                                    _owner.Progress?.Invoke(_fullText, Math.Min(characters / (double)Math.Max(1, _fullText.Length), 0.99));
                                }
                            }, CancellationToken.None);
                        }
                        stream.Write(chunk);
                        writtenSeconds += chunk.Length / (double)stream.SampleRate;
                    }
                    _spokenCharacters += sentence.Length;
                    lock (marks) marks.Add((writtenSeconds, _spokenCharacters));
                }
                if (stream is not null) await stream.DrainAsync(ct);
                result = (true, "Local voice finished");
            }
            catch (OperationCanceledException)
            {
                stream?.Abort();
                result = (false, "Playback stopped");
            }
            catch (Exception error) when (error is InvalidOperationException or TimeoutException or IOException
                                              or HttpRequestException or GpuFailureException or InvalidDataException)
            {
                Log.Error("Local voice failed", error);
                stream?.Abort();
                result = (false, $"Local voice failed: {error.Message}");
            }
            finally
            {
                // Stop the progress loop before reporting the end, so no late progress update
                // arrives after Completed and marks the reply as still being read.
                progressStop.Cancel();
                if (progressLoop is not null) await progressLoop;
                stream?.Dispose();
            }
            if (result.Success) _owner.Progress?.Invoke(_fullText, 1);
            Log.Info($"{result.Message} characters={_spokenCharacters}");
            Finish(result.Success, result.Message);
        }

        private void Finish(bool success, string message)
        {
            if (Finished) return;
            Finished = true;
            // Reset has already detached this session. Its cancellation may finish
            // after the next reply starts playing.
            if (!_cancel.IsCancellationRequested) _owner.Completed?.Invoke(success, message);
        }
    }
}
