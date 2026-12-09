using System.Threading.Channels;
using LiveAI.Core.Diagnostics;
using LiveAI.Core.Platform;

namespace LiveAI.Core.Voice;

/// <summary>
/// Reads a reply aloud while it is still being written: finished sentences are queued as they
/// appear, synthesized one ahead of playback, and played through one audio stream.
/// </summary>
public sealed class LocalVoice : IDisposable
{
    private readonly AudioCppSpeechServer _server;
    private readonly IAudioOutput _output;
    private readonly object _gate = new();

    private Session? _session;

    public event Action<string>? Started;                 // status message
    public event Action<string, double>? Progress;         // full text, fraction
    public event Action<bool, string>? Completed;         // success, message

    public LocalVoice(AudioCppSpeechServer server, IAudioOutput output)
    {
        _server = server;
        _output = output;
    }

    public bool IsPlaying { get { lock (_gate) return _session is { Finished: false }; } }

    /// <summary>Warm the model in the background so the first reply speaks sooner.</summary>
    public void Preload() => Task.Run(async () =>
    {
        try
        {
            if (_server.Status().Ok) await _server.EnsureStartedAsync(CancellationToken.None);
        }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException or IOException or HttpRequestException)
        {
            Log.Warning($"audio.cpp background preload skipped: {error.Message}");
        }
    });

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
            if (_session is { Finished: false } session) session.Enqueue(message);
            else
            {
                _session = new Session(this, message);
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
            _session ??= new Session(this, text);
            _session.Update(text, final);
        }
    }

    public void Dispose() => Stop();

    private sealed class Session
    {
        private readonly LocalVoice _owner;
        private readonly Channel<string> _sentences = Channel.CreateUnbounded<string>();
        private readonly CancellationTokenSource _cancel = new();
        private readonly Dictionary<string, int> _seen = new();
        private string _longest = "";
        private string _tentativeKey = "";
        private string _fullText;
        private int _spokenCharacters;
        private bool _closed;

        public bool Finished { get; private set; }

        public Session(LocalVoice owner, string text)
        {
            _owner = owner;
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
            _longest = text;
            _fullText = text;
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

            async Task<List<float[]>> Synthesize(string sentence)
            {
                var chunks = new List<float[]>();
                await foreach (var chunk in _owner._server.SynthesizeAsync(sentence, ct)) chunks.Add(chunk);
                return chunks;
            }
            async Task<string?> ReadNextAsync() =>
                await reader.WaitToReadAsync(ct) && reader.TryRead(out var sentence) ? sentence : null;

            try
            {
                var sentence = await ReadNextAsync();
                var synthesis = sentence is null ? null : Synthesize(sentence);
                while (sentence is not null && synthesis is not null)
                {
                    var audio = await synthesis;
                    var spoken = sentence;
                    // Synthesize the next known sentence while this one plays.
                    if (reader.TryRead(out var queued)) { sentence = queued; synthesis = Synthesize(queued); }
                    else { sentence = null; synthesis = null; }

                    if (audio.Count > 0)
                    {
                        if (stream is null)
                        {
                            stream = _owner._output.Open(_owner._server.SampleRate);
                            _owner.Started?.Invoke($"Playing with audio.cpp on {_owner._server.Device}…");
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
                        foreach (var chunk in audio)
                        {
                            stream.Write(chunk);
                            writtenSeconds += chunk.Length / (double)stream.SampleRate;
                        }
                    }
                    _spokenCharacters += spoken.Length;
                    lock (marks) marks.Add((writtenSeconds, _spokenCharacters));

                    if (synthesis is null)
                    {
                        sentence = await ReadNextAsync();
                        synthesis = sentence is null ? null : Synthesize(sentence);
                    }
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
            if (!_cancel.IsCancellationRequested || !success) _owner.Completed?.Invoke(success, message);
        }
    }
}
