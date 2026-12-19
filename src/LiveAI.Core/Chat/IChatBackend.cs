namespace LiveAI.Core.Chat;

/// <summary>All pictures are supplied at send time, in display order, even when a
/// composer already staged some of them during dictation or via the screenshot hotkey.</summary>
public sealed record ChatRequest(string SessionId, string Text, IReadOnlyList<byte[]> Pictures,
    bool UseStagedAttachments = false);

/// <summary>One active connection. Calls return immediately. Events may arrive on a worker thread.</summary>
public interface IChatBackend : IAsyncDisposable
{
    string DisplayName(string providerId);
    Capability Capabilities(string providerId);
    void Start();
    void RequestReconnect();
    void Show();
    void OpenChat(string providerId);
    void RequestSend(ChatRequest request);
    void RequestStopReply();

    event Action<string>? StatusChanged;
    event Action<bool>? ConnectionChanged;
    event Action<ChatSession?>? SessionChanged;
    event Action<string>? OpeningFailed;
    event Action<bool, string, string>? SendFinished;
    event Action<string, string>? ResponseChanged;
    event Action<string, IReadOnlyList<ReplyLink>>? ResponseHtmlChanged;
    event Action<bool, string>? ResponseFinished;
}

/// <summary>A native CLI provider with folder-scoped sessions and local speech recognition.</summary>
public interface ILocalChatBackend : IChatBackend, IChatHistory
{
    string ProviderId { get; }
    Configuration.ChatPrompt? OpeningPrompt { get; set; }
    /// <summary>Start one chat with its own instructions, leaving the selected prompt unchanged.</summary>
    void OpenProjectChat(string sessionId, ChatProject project, Configuration.ChatPrompt? openingPrompt);
    string RestoreChat { get; set; }
    event Action<string>? ChatOpened;
    /// <summary>Cumulative speech text, excluding tables and code blocks. The final update closes playback.</summary>
    event Action<string, bool>? LocalVoiceUpdated;
}

public interface IChatHistory
{
    void RequestProjects(string sessionId);
    /// <summary>A null project detaches the active chat and opens an empty draft without sending anything.</summary>
    void SwitchProject(string sessionId, ChatProject? project);
    void OpenProjectChat(string sessionId, ChatProject project);
    event Action<string, IReadOnlyList<ChatProject>, string>? ProjectsLoaded;
    event Action<string, string>? ConversationTitleChanged;
    void RequestRecentChats(string sessionId, ChatProject? project = null);
    void OpenRecentChat(string sessionId, RecentChat chat);
    event Action<string, IReadOnlyList<RecentChat>, string>? RecentChatsLoaded;
}

public interface IModelPicker
{
    void RequestModelOptions(string sessionId);
    void RequestSelectModel(string sessionId, string modelId, string thinkingId);
    event Action<string, ModelPickerState>? ModelStateChanged;
    event Action<bool, string>? ModelSelected;
}

public interface IChatDictation
{
    CancellationTokenSource RequestStartDictation(string sessionId, byte[]? screenshotWebp);
    void RequestFinishDictation(string sessionId);
    void RequestCancelDictation(string sessionId);
    event Action<bool, string>? DictationStarted;
    event Action<bool, string, string>? DictationFinished;
}

/// <summary>Optional remote composer and voice features of a chat website.</summary>
public interface IWebChatFeatures : IChatDictation
{
    void RequestAddScreenshot(string sessionId, byte[] webp);
    void RequestRemoveAttachment(string sessionId, int fromEnd);
    void RequestClearAttachments(string sessionId);
    void RequestStopReading();

    event Action<string, bool>? LocalVoiceUpdated;
    event Action<string>? LocalVoiceAnnouncement;
    event Action<string>? ReadingStarted;
    event Action<string, double>? ReadingProgress;
    event Action<bool, string>? ReadingFinished;
    event Action<bool, string>? ClearFinished;
}
