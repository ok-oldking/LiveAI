using LiveAI.Core;
using LiveAI.Core.Chat;
using LiveAI.Core.Configuration;
using LiveAI.Core.Diagnostics;
using Xunit.Abstractions;

namespace LiveAI.Tests;

/// <summary>
/// Opt in with LIVEAI_LIVE_CHAT=chatgpt or gemini and run LiveChatCheck with LiveAI closed.
/// Uses LiveAI's signed-in profile and sends two text messages to the selected site.
/// </summary>
[Collection("Live chat")]
public class LiveChatCheck(ITestOutputHelper output)
{
    [SkippableFact]
    public async Task FollowUpUsesOpeningPrompt()
    {
        var site = Environment.GetEnvironmentVariable("LIVEAI_LIVE_CHAT");
        Skip.IfNot(site is "chatgpt" or "gemini");
        var previous = AppPaths.ConfigDirectory;
        AppPaths.ConfigDirectory = AppPaths.DefaultConfigDirectory(AppPaths.AppFolderName);
        void LogMessage(LogLevel level, string text) => output.WriteLine($"{level} {text.Split('\n')[0]}");
        Log.Written += LogMessage;
        try
        {
            Assert.True(Directory.Exists(AppPaths.BrowserProfileDirectory), "Sign in through LiveAI first.");
            var settings = new SettingsStore(AppPaths.ConfigFile).Settings;
            var code = "LIVEAI-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
            var prompt = $"This is a LiveAI test. For this conversation only, the test label is {code}. Reply only READY now.";
            var options = new BrowserOptions(settings.BrowserHeadless, site!, ["chrome", "msedge"], prompt, settings.ChatModels);
            await using var chat = new ChatBrowser(options) { UsesLocalVoice = _ => true };
            var ready = new TaskCompletionSource<ChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var text = "";
            ModelPickerState? model = null;
            chat.ModelStateChanged += (_, state) =>
            {
                output.WriteLine($"Model options: {state.Models.Count}, selected: {state.Selected?.Label} {state.SelectedThinkingLabel}");
                model = state;
            };
            chat.StatusChanged += output.WriteLine;
            chat.OpeningFailed += error => ready.TrySetException(new InvalidOperationException(error));
            chat.SessionChanged += session => { if (session is not null) ready.TrySetResult(session); };
            chat.SendFinished += (success, _, message) =>
            {
                output.WriteLine(message);
                if (!success) reply.TrySetException(new InvalidOperationException(message));
            };
            chat.ResponseChanged += (status, value) =>
            {
                output.WriteLine($"{status} ({value.Length} characters)");
                text = value;
            };
            chat.ResponseFinished += (success, message) =>
            {
                if (success) reply.TrySetResult(text);
                else reply.TrySetException(new InvalidOperationException(message));
            };
            chat.Start();
            var session = await ready.Task.WaitAsync(TimeSpan.FromSeconds(90));
            Assert.Equal(site, session.ProviderId);
            chat.RequestSend(session.Id, "Repeat just the LiveAI test label from the first message of this conversation.", null, false);
            var answer = await reply.Task.WaitAsync(TimeSpan.FromSeconds(120));
            Assert.Equal(code, answer.Trim());
            Assert.NotNull(model);
            if (settings.ChatModels.TryGetValue(site!, out var saved) && model.Models.Any(m => m.Id == saved.ModelId))
                Assert.Equal(saved.ModelId, model.SelectedModelId);
        }
        finally
        {
            Log.Written -= LogMessage;
            AppPaths.ConfigDirectory = previous;
        }
    }
}

[CollectionDefinition("Live chat", DisableParallelization = true)]
public class LiveChatCollection;
