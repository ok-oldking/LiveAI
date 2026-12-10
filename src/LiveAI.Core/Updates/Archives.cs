using System.IO.Compression;
using SharpCompress.Archives;
using SharpCompress.Common;

namespace LiveAI.Core.Updates;

/// <summary>
/// Unpacks a whole package, which is what happens when it cannot be range-read: LiveAI's own packages
/// are zips, and a mirror's incremental package is whatever it built, usually 7z.
/// </summary>
public static class Archives
{
    // SharpCompress caps LZMA dictionaries at 64 MiB against hostile input. A mirror's packages are
    // built with 7-Zip's "ultra" settings, whose dictionary is larger, and every download is hash-checked.
    private const long MaxDictionaryBytes = 512L * 1024 * 1024;

    static Archives()
    {
        if (DictionarySizeLimits.Lzma < MaxDictionaryBytes) DictionarySizeLimits.Lzma = MaxDictionaryBytes;
        if (DictionarySizeLimits.Lzma2 < MaxDictionaryBytes) DictionarySizeLimits.Lzma2 = MaxDictionaryBytes;
    }

    public static void Extract(string archivePath, string destinationDirectory, CancellationToken token = default)
    {
        Directory.CreateDirectory(destinationDirectory);
        // Go by the content, not the name: a mirror may serve a zip under a .7z name.
        if (IsZip(archivePath)) ExtractZip(archivePath, destinationDirectory, token);
        else ExtractSolid(archivePath, destinationDirectory, token);
    }

    /// <summary>Whether the file starts with a zip signature.</summary>
    public static bool IsZip(string path)
    {
        Span<byte> head = stackalloc byte[4];
        using var stream = File.OpenRead(path);
        if (stream.ReadAtLeast(head, 4, throwOnEndOfStream: false) < 4) return false;
        return head[0] == 'P' && head[1] == 'K' && ((head[2] == 3 && head[3] == 4) || (head[2] == 5 && head[3] == 6));
    }

    private static void ExtractZip(string archivePath, string destination, CancellationToken token)
    {
        using var zip = ZipFile.OpenRead(archivePath);
        foreach (var entry in zip.Entries.Where(e => !string.IsNullOrEmpty(e.Name)))
        {
            token.ThrowIfCancellationRequested();
            var target = SafeCombine(destination, entry.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: true);
        }
    }

    private static void ExtractSolid(string archivePath, string destination, CancellationToken token)
    {
        using var archive = ArchiveFactory.OpenArchive(archivePath);
        // Read the entries in order: opening each on its own in a solid archive re-decompresses the
        // block from its start every time, which turns extraction quadratic.
        using var reader = archive.ExtractAllEntries();
        while (reader.MoveToNextEntry())
        {
            token.ThrowIfCancellationRequested();
            var entry = reader.Entry;
            if (entry.IsDirectory || string.IsNullOrWhiteSpace(entry.Key)) continue;

            var target = SafeCombine(destination, entry.Key);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
            reader.WriteEntryTo(output);
        }
    }

    /// <summary>Joins and rejects an entry that would land outside the destination folder.</summary>
    private static string SafeCombine(string destination, string relativePath)
    {
        var root = Path.GetFullPath(destination);
        var combined = Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        if (!combined.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"The package entry '{relativePath}' points outside the folder it is unpacked into.");
        return combined;
    }
}
