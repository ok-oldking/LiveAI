using LiveAI.Core.Diagnostics;

namespace LiveAI.Core.Chat;

/// <summary>Screenshots written to temporary files for Codex to read; removed on dispose.</summary>
internal sealed class CodexImageFiles : IDisposable
{
    private readonly List<string> _files = [];
    public IReadOnlyList<string> Files => _files;

    public async Task WriteAsync(IReadOnlyList<byte[]> pictures, CancellationToken token)
    {
        foreach (var webp in pictures)
        {
            var path = Path.Combine(Path.GetTempPath(), $"LiveAI-{Guid.NewGuid():N}.webp");
            await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, true);
            _files.Add(path);
            await file.WriteAsync(webp, token);
        }
    }

    public void Dispose()
    {
        foreach (var path in _files)
        {
            try { File.Delete(path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Log.Warning($"Could not remove a temporary screenshot ({error.HResult}).");
            }
        }
        _files.Clear();
    }
}
