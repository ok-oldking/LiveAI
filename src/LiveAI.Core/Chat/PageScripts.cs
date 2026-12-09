using System.Collections.Concurrent;
using System.Reflection;

namespace LiveAI.Core.Chat;

/// <summary>JavaScript run in chat pages, kept as embedded .js files under Scripts/.</summary>
public static class PageScripts
{
    private static readonly ConcurrentDictionary<string, string> Cache = new();

    public static string Get(string name) => Cache.GetOrAdd(name, static key =>
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"LiveAI.Scripts.{key}.js")
            ?? throw new InvalidOperationException($"Missing page script {key}");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    public static string ResponseContent => Get("content.response_content_script");
    public static string MediaTracker => Get("media.media_tracker_script");
    public static string MediaProgress => Get("media.media_progress_script");
    public static string MediaStop => Get("media.media_stop_script");
}
