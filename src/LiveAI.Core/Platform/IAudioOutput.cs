namespace LiveAI.Core.Platform;

/// <summary>A stream of mono 32-bit float samples played as they arrive.</summary>
public interface IAudioStream : IDisposable
{
    int SampleRate { get; }
    void Write(ReadOnlySpan<float> samples);
    /// <summary>Seconds of audio written but not played yet.</summary>
    double BufferedSeconds { get; }
    /// <summary>Seconds of audio played so far.</summary>
    double PlayedSeconds { get; }
    /// <summary>Wait until everything written has been played, or the token is cancelled.</summary>
    Task DrainAsync(CancellationToken cancellationToken);
    /// <summary>Stop at once and drop what is still buffered.</summary>
    void Abort();
}

public interface IAudioOutput
{
    IAudioStream Open(int sampleRate);
}
