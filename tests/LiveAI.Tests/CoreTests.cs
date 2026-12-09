using System.Text.Json;
using LiveAI.Core.Chat;
using LiveAI.Core.Configuration;
using LiveAI.Core.Localization;

namespace LiveAI.Tests;

public class SettingsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("liveai-tests-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void ReadsThePythonAppsSnakeCaseKeys()
    {
        var path = Path.Combine(_folder, "config.json");
        File.WriteAllText(path, """
            {"hotkey_hold": "F8", "capture_cursor": false, "subtitle_rows": 6,
             "chat_models": {"chatgpt": {"model_id": "gpt-5", "thinking_id": "high"}},
             "audiocpp_seed": "42", "some_old_key": 1}
            """);
        var settings = new SettingsStore(path).Settings;
        Assert.Equal("F8", settings.HotkeyHold);
        Assert.False(settings.CaptureCursor);
        Assert.Equal(6, settings.SubtitleRows);
        Assert.Equal("high", settings.ChatModels["chatgpt"].ThinkingId);
        Assert.Equal(42, settings.AudiocppSeed);
    }

    [Fact]
    public void ReplacesOutOfRangeValues()
    {
        var settings = new AppSettings
        {
            Language = "fr", SubtitleRows = 50, PetIdleMode = "sometimes", BrowserMode = "other",
            BrowserProfile = "..", WindowGeometry = [1, 2, 3], AudiocppSeed = -5,
        };
        settings.Normalize();
        var defaults = new AppSettings();
        Assert.Equal(defaults.Language, settings.Language);
        Assert.Equal(defaults.SubtitleRows, settings.SubtitleRows);
        Assert.Equal(defaults.PetIdleMode, settings.PetIdleMode);
        Assert.Equal(defaults.BrowserMode, settings.BrowserMode);
        Assert.Equal("", settings.BrowserProfile);
        Assert.Empty(settings.WindowGeometry);
        Assert.Equal(-1, settings.AudiocppSeed);
    }

    [Fact]
    public void SavesAndReadsBack()
    {
        var path = Path.Combine(_folder, "nested", "config.json");
        var store = new SettingsStore(path);
        Assert.True(store.IsFirstRun);
        store.Update(s => s.HotkeyAddScreenshot = "Ctrl+Shift+S");
        store.SaveNow();
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal("Ctrl+Shift+S", json.RootElement.GetProperty("hotkey_add_screenshot").GetString());
        Assert.False(new SettingsStore(path).IsFirstRun);
    }
}

public class LocalizationTests
{
    [Fact]
    public void EveryChineseStringKeepsItsPlaceholders()
    {
        foreach (var (key, value) in ChineseCatalog.Strings)
            for (var i = 0; i < 3; i++)
                Assert.True(key.Contains($"{{{i}}}") == value.Contains($"{{{i}}}"), $"Placeholder {{{i}}} differs in: {key}");
    }

    [Fact]
    public void RetranslatesTextShownInTheOtherLanguage()
    {
        try
        {
            Localizer.Instance.SetLanguage("zh");
            Assert.Equal("回复完成", Localizer.T("Reply complete"));
            Localizer.Instance.SetLanguage("en");
            Assert.Equal("Reply complete", Localizer.Retranslate("回复完成"));
            Assert.Equal("Something new", Localizer.Retranslate("Something new"));
        }
        finally { Localizer.Instance.SetLanguage("en"); }
    }
}

public class ChatHelperTests
{
    [Theory]
    [InlineData("https://chatgpt.com/c/123", "chatgpt")]
    [InlineData("https://gemini.google.com/app", "gemini")]
    [InlineData("http://chatgpt.com/", null)]
    [InlineData("https://example.com/chatgpt.com", null)]
    public void RecognizesChatSites(string url, string? expected) => Assert.Equal(expected, ChatProviders.IdForUrl(url));

    [Theory]
    [InlineData("ThinkingThinking", "Thinking")]
    [InlineData("Thinking Thinking", "Thinking")]
    [InlineData("Searching the webSearching the webSearching the web", "Searching the web")]
    [InlineData("Thinking", "Thinking")]
    [InlineData("aa", "aa")]
    public void CollapsesLabelsRepeatedByAnimations(string label, string expected) =>
        Assert.Equal(expected, ChatGptProvider.CollapseRepeatedLabel(label));

    [Fact]
    public void EstimatesReadingTimeForEnglishAndChinese()
    {
        Assert.Equal(2.0, ChatBrowser.EstimatedReadingSeconds("Hi"));
        var english = ChatBrowser.EstimatedReadingSeconds(string.Join(' ', Enumerable.Repeat("word", 60)));
        Assert.InRange(english, 25, 40);
        var chinese = ChatBrowser.EstimatedReadingSeconds(new string('字', 70));
        Assert.InRange(chinese, 15, 25);
    }

    [Fact]
    public void ReadsTheDevToolsActivePortFile()
    {
        var file = Path.GetTempFileName();
        try
        {
            // No browser listens on port 1, so the endpoint is rejected.
            File.WriteAllText(file, "1\n/devtools/browser/abc\n");
            Assert.Null(BrowserDiscovery.EndpointFromActivePort(file));
            File.WriteAllText(file, "not a port");
            Assert.Null(BrowserDiscovery.EndpointFromActivePort(file));
        }
        finally { File.Delete(file); }
    }
}

public class BrowserProfileImportTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("liveai-profile-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void CopiesSignInsButNotCachesOrLocks()
    {
        var legacy = Path.Combine(_folder, "legacy");
        Directory.CreateDirectory(Path.Combine(legacy, "Default", "Network"));
        Directory.CreateDirectory(Path.Combine(legacy, "Default", "Cache"));
        File.WriteAllText(Path.Combine(legacy, "Local State"), "{}");
        File.WriteAllText(Path.Combine(legacy, "Default", "Network", "Cookies"), "cookies");
        File.WriteAllText(Path.Combine(legacy, "Default", "Cache", "data_0"), "cache");
        File.WriteAllText(Path.Combine(legacy, "SingletonLock"), "");
        var target = Path.Combine(_folder, "new");

        Assert.True(BrowserProfileImport.ImportIfNew(legacy, target));
        Assert.True(File.Exists(Path.Combine(target, "Local State")));
        Assert.Equal("cookies", File.ReadAllText(Path.Combine(target, "Default", "Network", "Cookies")));
        Assert.False(Directory.Exists(Path.Combine(target, "Default", "Cache")));
        Assert.False(File.Exists(Path.Combine(target, "SingletonLock")));

        // A profile LiveAI has already used is never overwritten.
        File.WriteAllText(Path.Combine(target, "Default", "Network", "Cookies"), "mine");
        Assert.False(BrowserProfileImport.ImportIfNew(legacy, target));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(target, "Default", "Network", "Cookies")));
    }

    [Fact]
    public void SkipsWhenThereIsNothingToImport() =>
        Assert.False(BrowserProfileImport.ImportIfNew(Path.Combine(_folder, "missing"), Path.Combine(_folder, "new")));
}
