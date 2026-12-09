namespace LiveAI.Core;

/// <summary>Per-user folders. Each OS keeps app data in its own conventional place.</summary>
public static class AppPaths
{
    public const string AppFolderName = "LiveAI";

    public static string ConfigDirectory { get; set; } = DefaultConfigDirectory(AppFolderName);

    public static string ConfigFile => Path.Combine(ConfigDirectory, "config.json");
    public static string LogDirectory => Path.Combine(ConfigDirectory, "logs");
    public static string BrowserProfileDirectory => Path.Combine(ConfigDirectory, "Browser Profile");
    public static string DownloadedPetsDirectory => Path.Combine(ConfigDirectory, "pets");
    public static string SpeechModelsDirectory => Path.Combine(ConfigDirectory, "models", "stt");

    /// <summary>Speech models the Python app downloaded; matching files are copied instead of downloaded again.</summary>
    public static string LegacySpeechModelsDirectory => Path.Combine(DefaultConfigDirectory("Live GPT"), "models", "sherpa-onnx", "stt");

    /// <summary>The Python app's settings, imported once on first start.</summary>
    public static string LegacyConfigFile => Path.Combine(DefaultConfigDirectory("Live GPT"), "config.json");

    /// <summary>The Python app's browser profile, copied once so sign-ins carry over.</summary>
    public static string LegacyBrowserProfileDirectory => Path.Combine(DefaultConfigDirectory("Live GPT"), "Browser Profile");

    /// <summary>Pets shipped beside the executable.</summary>
    public static string BundledPetsDirectory => Path.Combine(AppContext.BaseDirectory, "pets");

    public static string DefaultConfigDirectory(string name)
    {
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), name);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsMacOS())
            return Path.Combine(home, "Library", "Application Support", name);
        var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        return Path.Combine(string.IsNullOrEmpty(xdg) ? Path.Combine(home, ".config") : xdg, name.ToLowerInvariant().Replace(' ', '-'));
    }
}
