namespace LiveAI.Core.Platform;

public enum CaptureKind { Display, Window }

/// <summary>A display or a window that can be captured.</summary>
/// <param name="Key">Stable across restarts, used to remember the choice.</param>
/// <param name="Handle">The native window or monitor handle (0 when not applicable).</param>
public sealed record CaptureSource(string Key, CaptureKind Kind, string Title, nint Handle, string Detail = "")
{
    public override string ToString() => Title;
}

public interface IScreenCapture
{
    /// <summary>Displays first, then visible top-level windows other than <paramref name="excluded"/>.</summary>
    IReadOnlyList<CaptureSource> ListSources(IReadOnlySet<nint> excluded);

    /// <summary>Capture as lossless WebP, scaled so the long edge is at most 1920 px.</summary>
    byte[] CaptureWebp(CaptureSource source, bool includeCursor);

    /// <summary>The window in front right now, as a capture source, if it is capturable.</summary>
    CaptureSource? ForegroundSource(IReadOnlySet<nint> excluded);
}
