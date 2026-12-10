using System.Text.Json;
using LiveAI.Core.Diagnostics;
using static LiveAI.Core.Localization.Localizer;

namespace LiveAI.Core.Updates;

/// <summary>What a range update turned out to cost, for the log and the progress line.</summary>
public sealed record RangeUpdateResult(string PayloadDirectory, int ChangedFiles, int TotalFiles, long FetchedBytes, int Requests);

/// <summary>
/// Builds an update out of the newest release's full package without downloading it: the package's
/// index says where each file sits, the file list inside it says what the new version consists of, and
/// only the files whose hash differs from the installed copy are fetched, with HTTP range requests.
/// <para>
/// This is why a release needs no separate update package, and why the size of an update depends on
/// what actually changed rather than on how many releases were skipped.
/// </para>
/// </summary>
public static class RangeUpdate
{
    /// <summary>Neighbouring files are fetched together when no more than this lies between them.</summary>
    public const long MergeGap = 256 * 1024;

    /// <summary>Above this many requests the whole package is the better download.</summary>
    public const int MaxRequests = 48;

    /// <summary>Above this share of the package, likewise.</summary>
    public const double MaxShareOfPackage = 0.6;

    /// <summary>How many spans are fetched at once.</summary>
    public const int Workers = 6;

    /// <summary>
    /// Fills <paramref name="payloadDirectory"/> with the files of the new version that
    /// <paramref name="installedDirectory"/> does not already have, plus the new version's file list,
    /// ready for <see cref="AppUpdateService.Apply"/>.
    /// </summary>
    /// <exception cref="RangeUpdateException">
    /// The package cannot be read this way, or too much changed to be worth it. The caller downloads
    /// the whole package instead.
    /// </exception>
    public static async Task<RangeUpdateResult> PrepareAsync(
        IRemoteFile package,
        string installedDirectory,
        string payloadDirectory,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken token = default)
    {
        progress?.Report(new UpdateProgress(T("Checking"), 2, T("Reading the package index…")));
        var index = await ZipIndex.ReadAsync(package, token).ConfigureAwait(false);

        var manifest = await ReadManifestAsync(package, index, token).ConfigureAwait(false);
        if (manifest.Files.Count == 0) throw new RangeUpdateException("The package's file list is empty.");

        progress?.Report(new UpdateProgress(T("Checking"), 5, T("Comparing with the installed files…")));
        var wanted = await Task.Run(() => SelectChanged(index, manifest, installedDirectory), token).ConfigureAwait(false);
        if (wanted.Count == 0)
        {
            // Every file of the new version is already installed; only the file list has to be written.
            Directory.CreateDirectory(payloadDirectory);
            WriteManifest(payloadDirectory, manifest);
            return new RangeUpdateResult(payloadDirectory, 0, manifest.Files.Count, 0, 0);
        }

        var spans = MergeSpans(wanted, index);
        var fetching = spans.Sum(span => span.End - span.Start);
        if (spans.Count > MaxRequests)
            throw new TooMuchChangedException($"{wanted.Count} files changed, which needs {spans.Count} requests.");
        if (fetching > package.Length * MaxShareOfPackage)
            throw new TooMuchChangedException($"{fetching / 1048576d:F1} MB of a {package.Length / 1048576d:F1} MB package changed.");

        Log.Info($"Range update: {wanted.Count} of {manifest.Files.Count} files, {fetching / 1048576d:F1} MB in {spans.Count} requests");

        if (Directory.Exists(payloadDirectory)) Directory.Delete(payloadDirectory, recursive: true);
        Directory.CreateDirectory(payloadDirectory);

        long done = 0;
        await Parallel.ForEachAsync(
            spans,
            new ParallelOptions { MaxDegreeOfParallelism = Workers, CancellationToken = token },
            async (span, cancellation) =>
            {
                await FetchSpanAsync(package, span, payloadDirectory, cancellation).ConfigureAwait(false);
                var received = Interlocked.Add(ref done, span.End - span.Start);
                progress?.Report(new UpdateProgress(T("Downloading"), 5 + received * 80.0 / fetching,
                    $"{received / 1048576d:0.0} / {fetching / 1048576d:0.0} MB"));
            }).ConfigureAwait(false);

        progress?.Report(new UpdateProgress(T("Checking"), 88, T("Checking SHA-256…")));
        await Task.Run(() => VerifyFetched(wanted, payloadDirectory), token).ConfigureAwait(false);

        WriteManifest(payloadDirectory, manifest);
        return new RangeUpdateResult(payloadDirectory, wanted.Count, manifest.Files.Count, fetching, spans.Count);
    }

    /// <summary>The new version's own file list, which the build writes into the package last.</summary>
    private static async Task<AppFileManifest> ReadManifestAsync(IRemoteFile package, ZipIndex index, CancellationToken token)
    {
        var position = index.Entries.ToList().FindIndex(entry =>
            string.Equals(entry.Name, AppFileManifest.FileName, StringComparison.OrdinalIgnoreCase));
        if (position < 0) throw new RangeUpdateException($"The package has no {AppFileManifest.FileName}.");

        var entry = index.Entries[position];
        using var buffer = new MemoryStream();
        await using (var region = await package.OpenAsync(entry.HeaderOffset, index.RegionEnd(position) - entry.HeaderOffset, token).ConfigureAwait(false))
        {
            ZipIndex.WriteEntry(entry, region, buffer);
        }

        buffer.Position = 0;
        return JsonSerializer.Deserialize<AppFileManifest>(buffer)
               ?? throw new RangeUpdateException($"The package's {AppFileManifest.FileName} could not be read.");
    }

    private static void WriteManifest(string payloadDirectory, AppFileManifest manifest) =>
        File.WriteAllText(Path.Combine(payloadDirectory, AppFileManifest.FileName), JsonSerializer.Serialize(manifest));

    /// <summary>One file of the new version that has to be fetched, and where it sits in the package.</summary>
    private sealed record Wanted(ZipEntry Entry, int Position, string? Sha256);

    /// <summary>
    /// The files of the new version that the installed copy does not already have with the same hash.
    /// Whatever version is installed, this is the whole difference: no chain of releases is involved.
    /// </summary>
    private static List<Wanted> SelectChanged(ZipIndex index, AppFileManifest manifest, string installedDirectory)
    {
        var positions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < index.Entries.Count; i++) positions[index.Entries[i].Name] = i;

        var wanted = new List<Wanted>();
        foreach (var file in manifest.Files)
        {
            if (string.IsNullOrWhiteSpace(file.Path) || file.Path == AppFileManifest.FileName) continue;

            var installed = Path.Combine(installedDirectory, file.Path);
            if (File.Exists(installed) && !string.IsNullOrWhiteSpace(file.Sha256)
                && string.Equals(AppFileManifest.Sha256(installed), file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!positions.TryGetValue(file.Path, out var position))
                throw new RangeUpdateException($"The package's file list names {file.Path}, which the package does not contain.");
            wanted.Add(new Wanted(index.Entries[position], position, file.Sha256));
        }

        return wanted;
    }

    /// <summary>A run of the package to fetch in one request, and the files that come out of it.</summary>
    private sealed class Span(long start, long end, Wanted first)
    {
        public long Start { get; } = start;
        public long End { get; set; } = end;
        public List<Wanted> Files { get; } = [first];
    }

    /// <summary>
    /// Groups the wanted files into as few requests as possible: files that sit next to each other in
    /// the package, or close enough that reading past the gap is cheaper than another request, share one.
    /// </summary>
    private static List<Span> MergeSpans(List<Wanted> wanted, ZipIndex index)
    {
        var spans = new List<Span>();
        foreach (var file in wanted.OrderBy(w => w.Entry.HeaderOffset))
        {
            var start = file.Entry.HeaderOffset;
            var end = index.RegionEnd(file.Position);
            var last = spans.Count > 0 ? spans[^1] : null;
            if (last is not null && start - last.End <= MergeGap)
            {
                last.Files.Add(file);
                last.End = Math.Max(last.End, end);
            }
            else
            {
                spans.Add(new Span(start, end, file));
            }
        }

        return spans;
    }

    /// <summary>Reads one span and writes out every file that starts inside it.</summary>
    private static async Task FetchSpanAsync(IRemoteFile package, Span span, string payloadDirectory, CancellationToken token)
    {
        await using var region = await package.OpenAsync(span.Start, span.End - span.Start, token).ConfigureAwait(false);
        var position = span.Start;
        foreach (var file in span.Files.OrderBy(f => f.Entry.HeaderOffset))
        {
            // Skip whatever lies between the previous file and this one.
            while (position < file.Entry.HeaderOffset)
            {
                var skip = new byte[Math.Min(1 << 16, file.Entry.HeaderOffset - position)];
                var read = await region.ReadAsync(skip, token).ConfigureAwait(false);
                if (read <= 0) throw new RangeUpdateException("The package's span ended early.");
                position += read;
            }

            var target = Path.Combine(payloadDirectory, file.Entry.Name.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            long consumed;
            await using (var destination = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                consumed = ZipIndex.WriteEntry(file.Entry, region, destination);
            }

            position = file.Entry.HeaderOffset + consumed;
        }
    }

    private static void VerifyFetched(List<Wanted> wanted, string payloadDirectory)
    {
        foreach (var file in wanted)
        {
            var path = Path.Combine(payloadDirectory, file.Entry.Name.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path)) throw new RangeUpdateException($"{file.Entry.Name} was not written.");
            if (string.IsNullOrWhiteSpace(file.Sha256)) continue;
            if (!string.Equals(AppFileManifest.Sha256(path), file.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new RangeUpdateException($"{file.Entry.Name} came out of the package damaged.");
        }
    }
}
