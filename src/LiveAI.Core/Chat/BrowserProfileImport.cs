using LiveAI.Core.Diagnostics;

namespace LiveAI.Core.Chat;

/// <summary>
/// Copies the Python app's browser profile on first start so ChatGPT and Gemini stay signed in.
/// Chrome encrypts cookies with a key kept in "Local State", so the whole user data folder is
/// copied together; caches are left behind because Chrome rebuilds them.
/// </summary>
public static class BrowserProfileImport
{
    private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cache", "Code Cache", "GPUCache", "GrShaderCache", "ShaderCache", "DawnCache",
        "DawnGraphiteCache", "DawnWebGPUCache", "CacheStorage", "ScriptCache", "Crashpad",
        "component_crx_cache", "extensions_crx_cache", "optimization_guide_model_store",
    };

    private static readonly HashSet<string> SkippedFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "lockfile", "SingletonLock", "SingletonCookie", "SingletonSocket",
    };

    /// <summary>Copy <paramref name="legacy"/> into <paramref name="target"/> if the target was never used.</summary>
    /// <returns>True when a profile was imported.</returns>
    public static bool ImportIfNew(string legacy, string target)
    {
        if (File.Exists(Path.Combine(target, "Local State")) || !File.Exists(Path.Combine(legacy, "Local State")))
            return false;
        if (File.Exists(Path.Combine(legacy, "lockfile")) && IsLocked(Path.Combine(legacy, "lockfile")))
        {
            Log.Warning("The Python app's browser is open; its sign-ins were not imported");
            return false;
        }
        var skipped = 0;
        Copy(new DirectoryInfo(legacy), target, ref skipped);
        Log.Info($"Imported the browser profile from {legacy}" + (skipped > 0 ? $" ({skipped} files in use were skipped)" : ""));
        return true;
    }

    private static void Copy(DirectoryInfo source, string target, ref int skipped)
    {
        Directory.CreateDirectory(target);
        foreach (var file in source.EnumerateFiles())
        {
            if (SkippedFiles.Contains(file.Name)) continue;
            try { file.CopyTo(Path.Combine(target, file.Name), overwrite: true); }
            catch (IOException) { skipped++; }
            catch (UnauthorizedAccessException) { skipped++; }
        }
        foreach (var folder in source.EnumerateDirectories())
        {
            if (SkippedFolders.Contains(folder.Name) || folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            Copy(folder, Path.Combine(target, folder.Name), ref skipped);
        }
    }

    private static bool IsLocked(string file)
    {
        try
        {
            using var stream = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }
}
