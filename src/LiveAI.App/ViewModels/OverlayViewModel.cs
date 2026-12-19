using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LiveAI.App.Services;
using LiveAI.Core.Chat;
using LiveAI.Core.Configuration;
using LiveAI.Core.Diagnostics;
using LiveAI.Core.Platform;
using static LiveAI.Core.Localization.Localizer;

namespace LiveAI.App.ViewModels;

public enum DictationPhase { Idle, Starting, Listening, Finishing, Cancelling }

/// <summary>
/// The overlay's state and the voice → screenshot → send → reply flow, ported from the
/// Python controller. Chat and voice events arrive on worker threads and are posted here.
/// </summary>
public sealed partial class OverlayViewModel : ObservableObject
{
    private const int MinVoiceSendCharacters = 2;
    private const string NoScreenshotKey = "none";
    private static readonly TimeSpan AddedScreenshotLifetime = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ShortHold = TimeSpan.FromMilliseconds(500);

    private readonly AppHost _host;
    private readonly DispatcherTimer _addedScreenshotTimer;
    private readonly DispatcherTimer _desktopTimer;

    // Dictation
    private string? _dictationTabId;
    private bool _dictationHeld;
    private bool _sendOnFinish;
    private bool _includeScreenshot;
    private bool _dictationScreenshotAttached;
    private DateTime _pressedAt;
    private CancellationTokenSource? _startCancel;
    // With local recording the screenshot taken at the press waits here until the text is sent.
    private byte[]? _dictationScreenshot;
    // The screenshot taken at the press, kept to show with the prompt once it is sent.
    private byte[]? _dictationPicture;
    private bool _localDictation;
    private bool _readLocalReply;
    // Backends serialize turns. Ignore the interrupted turn's remaining events until
    // its send fails or its response finishes, then submit the replacement.
    private bool _stopping;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    private ChatRequest? _followUp;

    // Screenshots the user added with the add-screenshot shortcut.
    private string? _addedScreenshotTabId;
    private readonly List<byte[]> _addedPictures = [];

    // Elevation warning
    private nint _elevatedWindow;
    private DateTime _elevatedSince;
    private readonly HashSet<nint> _elevationWarned = new();
    // The warning text while it is on screen, so it can be taken away when its window leaves the front.
    private string? _elevationMessage;

    public OverlayViewModel(AppHost host)
    {
        _host = host;
        CaptureSources.Add(NoScreenshotSource());
        _addedScreenshotTimer = new DispatcherTimer { Interval = AddedScreenshotLifetime };
        _addedScreenshotTimer.Tick += (_, _) => ExpireAddedScreenshots();
        _desktopTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _desktopTimer.Tick += (_, _) => CheckElevatedForeground();
        _isLocked = host.Settings.WindowLocked;
        _autoHide = host.Settings.AutoHide;
        RefreshPrompts();
        ConversationTitle = T("New conversation");
        ModelLabel = T("Model");
        WireChat(host.Chat);
        host.ChatChanged += chat =>
        {
            if (IsDictating)
            {
                if (_startCancel != null) _startCancel.Cancel();
                else if (_localDictation && _dictationTabId != null) CancelListening(_dictationTabId);
                ResetDictation();
            }
            IsConnected = false;
            _loadedProjects = [];
            _loadedProjectsProvider = null;
            _projectsRequest = null;
            PendingProject = null;
            _chosenProject = null;
            SelectedProject = null;
            OnChatSessionChanged(null);
            OnPropertyChanged(nameof(IsLocalChat));
            OnPropertyChanged(nameof(HasModelPicker));
            WireChat(chat);
            SetStatus(T(ConnectingStatus));
        };
        WireVoice();
        host.Platform.Hotkeys.Pressed += action => Dispatcher.UIThread.Post(() => OnHotkeyPressed(action));
        host.Platform.Hotkeys.Released += action => Dispatcher.UIThread.Post(() => OnHotkeyReleased(action));
        Instance.LanguageChanged += () => Dispatcher.UIThread.Post(RefreshLocalizedText);
        host.Store.Changed += () => Dispatcher.UIThread.Post(() =>
        {
            OnPropertyChanged(nameof(PetPath));
            OnPropertyChanged(nameof(PetIdleMode));
            OnPropertyChanged(nameof(PetIdleSeconds));
            OnPropertyChanged(nameof(ComposerHint));
            RefreshPrompts();
            if (IsLocked != Settings.WindowLocked) IsLocked = Settings.WindowLocked;
            if (AutoHide != Settings.AutoHide) AutoHide = Settings.AutoHide;
        });
    }

    /// <summary>Local agent chats allow one reply at a time and no automatic screenshots for typed messages.</summary>
    public bool IsLocalChat => _host.Chat is ILocalChatBackend;
    public bool HasModelPicker => _host.Chat is IModelPicker && Session != null;
    public bool CanNavigate => PendingProject == null && !IsDictating && !(IsLocalChat && IsReplyPending);
    private string ConnectingStatus => _host.Chat switch
    {
        ClaudeCodeBackend => "Connecting to Claude Code…",
        CodexAppServerBackend => "Connecting to Codex…",
        _ => "Connecting to the browser…"
    };
    private IChatDictation? RemoteDictation => _host.Chat as IChatDictation;
    private IWebChatFeatures? Web => _host.Chat as IWebChatFeatures;
    private AppSettings Settings => _host.Settings;

    // ------------------------------------------------------------------
    // Bindable state

    public ObservableCollection<CaptureSource> CaptureSources { get; } = [];
    public ObservableCollection<ReplyLink> Links { get; } = [];
    /// <summary>Earlier messages of the open conversation, above the latest prompt and reply.</summary>
    public ObservableCollection<ChatMessage> History { get; } = [];

    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(SendCommand))] private ChatSession? _session;
    [ObservableProperty] private CaptureSource? _selectedCaptureSource;
    [ObservableProperty] [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    [NotifyPropertyChangedFor(nameof(ShowStop))]
    private string _composerText = "";
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _statusIsError;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ConnectionLabel))] private bool _isConnected;
    [ObservableProperty] private string _browserStatus = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasConversation), nameof(ShowPromptBubble))] private string _prompt = "";
    /// <summary>The screenshots sent with <see cref="Prompt"/>, as data URLs.</summary>
    [ObservableProperty] private IReadOnlyList<string> _promptPictures = [];
    /// <summary>The screenshots added with the shortcut and not sent yet, as data URLs.</summary>
    [ObservableProperty] private IReadOnlyList<string> _pendingPictures = [];
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasReplyText))] private string _replyText = "";
    [ObservableProperty] private string _replyHtml = "";
    [ObservableProperty] private string _replyActivity = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsBusy), nameof(ShowStop))] private bool _isReplyPending;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsBusy), nameof(ShowStop))] private bool _isReading;
    [ObservableProperty] private double _readingProgress;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsListening), nameof(IsDictating), nameof(ShowStop), nameof(ComposerHint), nameof(ShowComposer))]
    private DictationPhase _dictation;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasAttachments), nameof(AttachmentLabel))] private int _attachedCount;
    [ObservableProperty] private string _modelLabel = "";
    [ObservableProperty] private IReadOnlyList<Choice> _promptChoices = [];
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(PromptLabel))] private Choice? _selectedPrompt;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ProjectLabel))] private ChatProject? _selectedProject;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProjectLabel), nameof(CanNavigate))]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    private ChatProject? _pendingProject;
    [ObservableProperty] private string _conversationTitle = "";
    public string ProjectLabel => T("Project - {0}", (PendingProject ?? SelectedProject)?.Name ?? T("None"));
    public string PromptLabel => T("Prompt - {0}", SelectedPrompt?.Label ?? T("None"));
    [ObservableProperty] private ModelPickerState _modelState = ModelPickerState.Empty;
    [ObservableProperty] private string _modelLoadError = "";
    [ObservableProperty] private bool _isLocked;
    [ObservableProperty] private bool _autoHide;
    [ObservableProperty] private string _petState = "idle";
    // The overlay has three views, chosen by where the mouse is (see OverlayWindow):
    // only the pet; the small view (a few subtitle rows of the reply); the full view
    // (header, whole conversation and composer).
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsSmallView), nameof(ShowComposer))] private bool _isExpanded;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsSmallView))] private bool _isContentVisible = true;
    [ObservableProperty] private double _replyMaxHeight = 520;
    /// <summary>The full view's conversation height chosen with the top edge; NaN fits the content.</summary>
    [ObservableProperty] private double _replyHeight = double.NaN;

    public bool IsSmallView => IsContentVisible && !IsExpanded;
    public bool ShowComposer => IsExpanded || IsDictating;
    public const double SubtitleLineHeight = 22;
    /// <summary>The small view shows three rows of the reply, as many as fit beside the pet.</summary>
    public const int SubtitleRows = 3;
    // A little extra so the third row is never cut by rounding.
    public double SubtitleHeight => SubtitleRows * SubtitleLineHeight + 2;
    /// <summary>Something is going on that the small view should show without the mouse over the pet.</summary>
    public bool NeedsAttention => IsBusy || IsDictating || StatusIsError || !IsConnected;
    public string PetPath => Settings.PetPath;
    public string PetIdleMode => Settings.PetIdleMode;
    public int PetIdleSeconds => Settings.PetIdleSeconds;

    public bool IsBusy => IsReplyPending || IsReading;
    public bool ShowStop => IsBusy && !IsDictating && string.IsNullOrWhiteSpace(ComposerText);
    public bool IsListening => Dictation == DictationPhase.Listening;
    public bool IsDictating => Dictation != DictationPhase.Idle;
    public bool HasAttachments => AttachedCount > 0;
    public string AttachmentLabel => AttachedCount == 1 ? T("1 screenshot") : T("{0} screenshots", AttachedCount);
    public bool HasConversation => Prompt.Length > 0 || ReplyText.Length > 0 || History.Count > 0;
    /// <summary>The latest prompt shows as a bubble above its reply, like the earlier ones.</summary>
    public bool ShowPromptBubble => Prompt.Length > 0;
    public bool HasReplyText => ReplyText.Length > 0;
    public string ConnectionLabel => IsConnected ? T("Connected") : T("Not connected");

    public string ComposerHint => Dictation switch
    {
        DictationPhase.Starting => T("Starting the microphone…"),
        DictationPhase.Listening => T("Listening… release to send"),
        DictationPhase.Finishing => T("Transcribing…"),
        DictationPhase.Cancelling => T("Cancelling…"),
        _ => T("Ask anything · hold {0} to talk", Settings.HotkeyHoldWithoutScreenshot),
    };

    /// <summary>Show the overlay (auto-hide mode); the view decides how.</summary>
    public event Action? RevealRequested;
    /// <summary>Hide after the given delay when nothing is happening.</summary>
    public event Action<int>? AutoHideRequested;
    public event Action? SettingsRequested;
    /// <summary>The close button: the app hides or quits, asking first unless told not to.</summary>
    public event Action? CloseRequested;
    /// <summary>Return keyboard focus to the app the user was in (the game).</summary>
    public event Action? RestoreFocusRequested;

    public void Start()
    {
        RefreshCaptureSources();
        _host.Platform.Hotkeys.SetBindings(_host.HotkeyBindings());
        _host.Platform.Hotkeys.Start();
        _host.Chat.Start();
        _desktopTimer.Start();
        if (_host.UsesLocalVoice) _host.Voice.Preload();
        _host.PreloadSpeech();
        SetStatus(T(ConnectingStatus));
    }

    private void RefreshLocalizedText()
    {
        RefreshPrompts();
        OnPropertyChanged(nameof(ProjectLabel));
        OnPropertyChanged(nameof(PromptLabel));
        if (Session?.Title == null) ConversationTitle = Retranslate(ConversationTitle);
        Status = Retranslate(Status);
        BrowserStatus = Retranslate(BrowserStatus);
        ReplyActivity = Retranslate(ReplyActivity);
        RefreshCaptureSources();
        OnPropertyChanged(nameof(ComposerHint));
        OnPropertyChanged(nameof(ConnectionLabel));
        OnPropertyChanged(nameof(AttachmentLabel));
    }

    private static CaptureSource NoScreenshotSource() => new(NoScreenshotKey, CaptureKind.Display, T("No screenshot"), 0);

    private void SetStatus(string message, bool error = false)
    {
        Status = message;
        StatusIsError = error;
        UpdatePet();
    }

    private void ShowError(string message, int hideAfterMs = 5_000)
    {
        RevealRequested?.Invoke();
        SetStatus(T(message), error: true);
        AutoHideRequested?.Invoke(hideAfterMs);
    }

    public bool CanAutoHide => !IsBusy && !IsDictating && !StatusIsError;

    private void UpdatePet()
    {
        PetState = StatusIsError ? "failed"
            : Dictation is DictationPhase.Listening or DictationPhase.Starting ? "waiting"
            : IsReading ? "review"
            : IsReplyPending || Dictation == DictationPhase.Finishing ? "running"
            : "idle";
    }

    partial void OnIsReplyPendingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanNavigate));
        UpdatePet();
    }
    partial void OnIsReadingChanged(bool value) => UpdatePet();
    partial void OnDictationChanged(DictationPhase value)
    {
        OnPropertyChanged(nameof(CanNavigate));
        UpdatePet();
    }

    // ------------------------------------------------------------------
    // Chat events

    private void WireChat(IChatBackend chat)
    {
        void Post(Action action) => Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_host.Chat, chat)) action();
        });
        chat.StatusChanged += message => Post(() =>
        {
            BrowserStatus = T(message);
            if (!IsBusy && !IsDictating && (Status.Length == 0 || !StatusIsError)) SetStatus(T(message));
        });
        chat.ConnectionChanged += connected => Post(() => IsConnected = connected);
        chat.SessionChanged += session => Post(() => OnChatSessionChanged(session));
        if (chat is IChatHistory history)
        {
            history.RecentChatsLoaded += (id, chats, error) => Post(() =>
            {
                if (id != Session?.Id) return;
                if (chats.FirstOrDefault(c => c.IsCurrent && !c.StartsChat) is { } current)
                    ConversationTitle = current.Title;
                RecentChatsLoaded?.Invoke(chats.Where(c => !c.StartsChat).ToList(), error);
            });
            history.ProjectsLoaded += (id, projects, error) => Post(() =>
            {
                if (_projectsRequest == id) _projectsRequest = null;
                if (id != Session?.Id) return;
                if (error.Length == 0)
                {
                    _loadedProjects = projects;
                    _loadedProjectsProvider = Session.ProviderId;
                }
                ProjectsLoaded?.Invoke(CachedProjects, error);
            });
            history.ConversationTitleChanged += (id, title) => Post(() =>
            {
                if (id == Session?.Id && !string.IsNullOrWhiteSpace(title)) ConversationTitle = title;
            });
        }
        chat.OpeningFailed += message => Post(() =>
        {
            PendingProject = null;
            ShowError(message);
        });
        chat.SendFinished += (success, text, message) => Post(() =>
        {
            if (_stopping)
            {
                if (!success) FinishInterruption();
                return;
            }
            if (!success && IsLocalChat && ComposerText.Length == 0) ComposerText = text;
            OnSendFinished(success, message);
        });
        chat.ResponseChanged += (activity, text) => Post(() =>
        {
            if (_stopping) return;
            ReplyActivity = T(activity);
            if (text.Length > 0 || ReplyText.Length == 0) ReplyText = text;
        });
        if (chat is ILocalChatBackend local)
            local.LocalVoiceUpdated += (text, final) => Post(() =>
            {
                if (_readLocalReply) _host.Voice.Update(text, final);
            });
        chat.ResponseHtmlChanged += (html, links) => Post(() =>
        {
            if (_stopping) return;
            ReplyHtml = html;
            if (!links.SequenceEqual(Links))
            {
                Links.Clear();
                foreach (var link in links) Links.Add(link);
            }
        });
        chat.ResponseFinished += (success, message) => Post(() =>
        {
            if (_stopping) { FinishInterruption(); return; }
            if (_readLocalReply)
            {
                _readLocalReply = false;
                if (!success) StopPlayback(announce: false);
            }
            OnResponseFinished(success, message);
        });
        if (chat is IChatDictation dictation)
        {
            dictation.DictationStarted += (success, message) => Post(() => OnDictationStarted(success, message));
            dictation.DictationFinished += (success, text, message) => Post(() => OnDictationFinished(success, text, message));
        }
        if (chat is IWebChatFeatures web) WireWebFeatures(web);
        if (chat is not IModelPicker picker) return;
        picker.ModelStateChanged += (tabId, state) => Post(() => OnModelStateChanged(tabId, state));
        picker.ModelSelected += (success, message) => Post(() =>
        {
            if (success) return;
            if (ModelState.Models.Count == 0) ModelLoadError = message;
            ShowError(message);
        });
    }

    private void WireWebFeatures(IWebChatFeatures web)
    {
        void Post(Action action) => Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_host.Chat, web)) action();
        });
        web.LocalVoiceUpdated += (text, final) => Post(() => { if (!_stopping) _host.Voice.Update(text, final); });
        web.LocalVoiceAnnouncement += message => Post(() => { if (!_stopping) _host.Voice.Announce(T(message)); });
        web.ReadingStarted += _ => Post(() => { IsReading = true; ReadingProgress = 0; });
        web.ReadingProgress += (_, fraction) => Post(() => { IsReading = true; ReadingProgress = fraction; });
        web.ReadingFinished += (success, message) => Post(() => OnReadingFinished(success, message));
        web.ClearFinished += (success, message) => Post(() => { if (!success) ShowError(message); });
    }

    private void WireVoice()
    {
        static void Post(Action action) => Dispatcher.UIThread.Post(action);
        _host.Dictation.Started += (success, message) => Post(() => OnDictationStarted(success, message));
        _host.Dictation.Finished += (success, text, message) => Post(() => OnDictationFinished(success, text, message));
        _host.Voice.Started += _ => Post(() =>
        {
            if (!_host.Voice.IsPlaying) return;
            IsReading = true;
            ReadingProgress = 0;
        });
        // Only Started turns reading on: a late progress update must not revive a finished reading.
        _host.Voice.Progress += (_, fraction) => Post(() => { if (IsReading) ReadingProgress = fraction; });
        _host.Voice.Completed += (success, message) => Post(() => OnReadingFinished(success, message));
    }

    private void OnChatSessionChanged(ChatSession? session)
    {
        // A first question can attach a workspace to this draft while the reply is pending.
        if (IsLocalChat && session != null && session.Id == Session?.Id)
        {
            Session = session;
            SelectedProject = session.Project;
            return;
        }
        Session = session;
        ModelLoadError = "";
        OnPropertyChanged(nameof(HasModelPicker));
        if (session is null)
        {
            StopPlayback(announce: false);
            ForgetAddedScreenshots(clearInBrowser: false);
            ClearConversation();
            ModelState = ModelPickerState.Empty;
            ConversationTitle = T("New conversation");
            ModelLabel = IsLocalChat ? T("Model") : "";
            SetStatus("");
            return;
        }
        SetStatus("");
        ConversationTitle = string.IsNullOrWhiteSpace(session.Title) ? T("New conversation") : session.Title;
        // Restoring a conversation does not opt its workspace into future prompt chats.
        if (PendingProject != null || _chosenProject != session.Project)
            _chosenProject = PendingProject == session.Project ? session.Project : null;
        SelectedProject = session.Project;
        PendingProject = null;
        if (IsLocalChat && _loadedProjectsProvider != session.ProviderId) RefreshProjects();
        ModelLabel = IsLocalChat ? T("Model") : _host.Chat.DisplayName(session.ProviderId);
        if (session.History is { Count: > 0 } messages)
        {
            var end = messages.Count;
            if (!messages[end - 1].IsUser)
            {
                var reply = messages[--end];
                ReplyText = reply.Text;
                ReplyHtml = reply.Html;
            }
            if (end > 0 && messages[end - 1].IsUser)
            {
                var question = messages[--end];
                Prompt = question.Text;
                PromptPictures = question.Pictures ?? [];
            }
            foreach (var message in messages.Take(end)) History.Add(message);
            OnPropertyChanged(nameof(HasConversation));
            HistoryChanged?.Invoke();
        }
    }

    public event Action<IReadOnlyList<RecentChat>, string>? RecentChatsLoaded;
    public event Action<IReadOnlyList<ChatProject>, string>? ProjectsLoaded;
    private IReadOnlyList<ChatProject> _loadedProjects = [];
    private string? _loadedProjectsProvider;
    private string? _projectsRequest;
    private ChatProject? _chosenProject;

    /// <summary>The selected prompt and active workspace are available even before the first history lookup.</summary>
    public IReadOnlyList<ChatProject> CachedProjects
    {
        get
        {
            if (Session is not { } session) return [];
            IReadOnlyList<ChatProject> saved = session.ProviderId == _loadedProjectsProvider ? _loadedProjects : [];
            if (_host.Chat is not ILocalChatBackend local) return saved;
            return local.WithLiveAI(session.Project == null ? saved : saved.Append(session.Project));
        }
    }

    public void RefreshProjects()
    {
        if (Session is not { } session || _host.Chat is not IChatHistory history || _projectsRequest == session.Id) return;
        _projectsRequest = session.Id;
        history.RequestProjects(session.Id);
    }

    public void SwitchProject(ChatProject? project)
    {
        if (!CanNavigate) return;
        if (project != null && project == SelectedProject) { _chosenProject = project; return; }
        if (Session is not { } session || _host.Chat is not IChatHistory history) return;
        // Keep sending disabled for None too, until the old conversation has been detached.
        PendingProject = project ?? new ChatProject("", T("None"), "");
        SetStatus(T("Loading conversation…"));
        history.SwitchProject(session.Id, project);
    }

    public void RefreshRecentChats()
    {
        if (Session is { } session) (_host.Chat as IChatHistory)?.RequestRecentChats(session.Id, SelectedProject);
    }

    public void OpenRecentChat(RecentChat chat)
    {
        if (Session is not { } session || IsDictating) return;
        _host.RefreshChatSettings();
        (_host.Chat as IChatHistory)?.OpenRecentChat(session.Id, chat);
    }

    private void OnModelStateChanged(string tabId, ModelPickerState state)
    {
        if (Session is not { } session || tabId != session.Id) return;
        ModelLoadError = "";
        ModelState = state;
        var selected = state.Selected;
        ModelLabel = selected is null ? (IsLocalChat ?
                (state.SelectedModelId.Length > 0 ? state.SelectedModelId : T("Model")) : _host.Chat.DisplayName(session.ProviderId))
            : state.SelectedThinkingLabel.Length > 0 ? $"{selected.Label} · {state.SelectedThinkingLabel}"
            : selected.Label;
    }

    public void SelectModel(string modelId, string thinkingId)
    {
        if (Session is not { } tab) return;
        if (!IsLocalChat) _host.Store.Update(s => s.ChatModels[tab.ProviderId] = new ModelChoice { ModelId = modelId, ThinkingId = thinkingId });
        (_host.Chat as IModelPicker)?.RequestSelectModel(tab.Id, modelId, thinkingId);
    }

    public void RefreshModelOptions()
    {
        ModelLoadError = "";
        if (Session is { } tab) (_host.Chat as IModelPicker)?.RequestModelOptions(tab.Id);
    }

    private void ClearConversation()
    {
        _stopping = false;
        FollowUp = null;
        History.Clear();
        Prompt = "";
        PromptPictures = [];
        ReplyText = "";
        ReplyHtml = "";
        ReplyActivity = "";
        IsReplyPending = false;
        Links.Clear();
        OnPropertyChanged(nameof(HasConversation));
        OnPropertyChanged(nameof(ShowPromptBubble));
        HistoryChanged?.Invoke();
    }

    private bool _refreshingPrompts;

    private void RefreshPrompts()
    {
        var prompts = Settings.Prompts[Instance.Language];
        var choices = prompts.Choices.Select(p => new Choice(p.Id, p.Name)).ToList();
        // A ComboBox can reselect the old item while its list is being replaced.
        _refreshingPrompts = true;
        try
        {
            if (!PromptChoices.SequenceEqual(choices)) PromptChoices = choices;
            SelectedPrompt = PromptChoices.First(p => p.Value == prompts.SelectedId);
        }
        finally { _refreshingPrompts = false; }
    }

    partial void OnSelectedPromptChanged(Choice? value)
    {
        var prompts = Settings.Prompts[Instance.Language];
        if (_refreshingPrompts || value is null || value.Value == prompts.SelectedId) return;
        _host.Store.Update(_ => prompts.SelectedId = value.Value);
        _host.RefreshChatSettings();
        if (IsLocalChat) RefreshProjects();
    }

    [RelayCommand]
    private Task NewChatAsync()
    {
        if (SelectedProject != null && _host.Chat is IChatHistory history && (!IsLocalChat || _chosenProject != null))
        {
            if (Session == null) { ShowError("Wait for the chat to be ready"); return Task.CompletedTask; }
            _host.RefreshChatSettings();
            history.OpenProjectChat(Session.Id, SelectedProject);
            return Task.CompletedTask;
        }
        return _host.OpenChatAsync(Session?.ProviderId ?? Settings.DefaultProvider);
    }

    /// <summary>The conversation was replaced; the window scrolls to its end.</summary>
    public event Action? HistoryChanged;

    /// <summary>Keep the finished exchange visible above the next one.</summary>
    private void ArchiveCurrentExchange()
    {
        if (Prompt.Length > 0) History.Add(new ChatMessage("user", Prompt, Pictures: PromptPictures));
        if (ReplyText.Length > 0 || ReplyHtml.Length > 0) History.Add(new ChatMessage("assistant", ReplyText, ReplyHtml));
        OnPropertyChanged(nameof(ShowPromptBubble));
    }

    // ------------------------------------------------------------------
    // Screenshot sources

    public void RefreshCaptureSources()
    {
        var current = SelectedCaptureSource?.Key ?? Settings.CaptureSource;
        IReadOnlyList<CaptureSource> sources;
        try { sources = _host.Platform.Capture.ListSources(OwnWindows()); }
        catch (Exception error)
        {
            Log.Error("Could not list screenshot sources", error);
            sources = [];
        }
        CaptureSources.Clear();
        CaptureSources.Add(NoScreenshotSource());
        foreach (var source in sources) CaptureSources.Add(Localized(source));
        _restoringSource = true;
        SelectedCaptureSource = CaptureSources.FirstOrDefault(s => s.Key == current)
            ?? (current == NoScreenshotKey ? CaptureSources[0] : CaptureSources.Skip(1).FirstOrDefault() ?? CaptureSources[0]);
        _restoringSource = false;
    }

    private bool _restoringSource;

    private static CaptureSource Localized(CaptureSource source) => source switch
    {
        { Kind: CaptureKind.Display, Title: "Whole screen" } => source with { Title = T("Whole screen") },
        { Kind: CaptureKind.Display } when source.Title.StartsWith("Screen ", StringComparison.Ordinal) =>
            source with { Title = T("Screen {0}", source.Title["Screen ".Length..]) },
        _ => source,
    };

    partial void OnSelectedCaptureSourceChanged(CaptureSource? value)
    {
        if (value is not null && !_restoringSource) _host.Store.Update(s => s.CaptureSource = value.Key);
    }

    /// <summary>Native handles of LiveAI's own windows, set by the views.</summary>
    public Func<IReadOnlySet<nint>> OwnWindows { get; set; } = () => new HashSet<nint>();

    /// <summary>
    /// The screenshot shortcut always sends a screenshot: with "No screenshot" picked (or nothing),
    /// it switches the picker to the whole screen.
    /// </summary>
    private void SelectWholeScreenIfNone()
    {
        if (ScreenshotSource is not null) return;
        if (CaptureSources.Count <= 1) RefreshCaptureSources();
        if (CaptureSources.FirstOrDefault(s => s.Kind == CaptureKind.Display) is { } screen) SelectedCaptureSource = screen;
    }

    private CaptureSource? ScreenshotSource =>
        SelectedCaptureSource is { Key: not NoScreenshotKey } source ? source : null;

    private bool SelectedChatAccepts(Capability capability) =>
        Session is { } tab && _host.Chat.Capabilities(tab.ProviderId).HasFlag(capability);

    /// <summary>
    /// Capture without LiveAI's own windows in the picture. They are hidden from capture only
    /// for this moment, so other tools (screenshots, recording, screen sharing) still see them.
    /// </summary>
    private async Task<byte[]?> CaptureAsync(CaptureSource source)
    {
        var cursor = Settings.CaptureCursor;
        var own = OwnWindows();
        foreach (var window in own) _host.Platform.Desktop.ExcludeFromCapture(window, true);
        try
        {
            // The compositor applies the exclusion on its next frame.
            await Task.Delay(50);
            return await Task.Run(() => _host.Platform.Capture.CaptureWebp(source, cursor));
        }
        finally
        {
            foreach (var window in own) _host.Platform.Desktop.ExcludeFromCapture(window, false);
        }
    }

    // ------------------------------------------------------------------
    // Hotkeys

    private void OnHotkeyPressed(HotkeyAction action)
    {
        switch (action)
        {
            case HotkeyAction.HoldWithScreenshot: _ = StartDictationAsync(sendOnFinish: true, includeScreenshot: true); break;
            case HotkeyAction.HoldWithoutScreenshot: _ = StartDictationAsync(sendOnFinish: true, includeScreenshot: false); break;
            case HotkeyAction.AddScreenshot: _ = AddScreenshotAsync(); break;
        }
    }

    private void OnHotkeyReleased(HotkeyAction action)
    {
        if (action is HotkeyAction.HoldWithScreenshot or HotkeyAction.HoldWithoutScreenshot) FinishDictation();
    }

    private void CheckElevatedForeground()
    {
        var desktop = _host.Platform.Desktop;
        var window = desktop.ElevatedForegroundWindow();
        if (window != _elevatedWindow)
        {
            _elevatedWindow = window;
            _elevatedSince = DateTime.UtcNow;
            DismissElevationWarning();
        }
        if (window == 0 || _elevationWarned.Contains(window) || DateTime.UtcNow - _elevatedSince < TimeSpan.FromSeconds(15)) return;
        _elevationWarned.Add(window);

        var title = desktop.WindowTitle(window).Trim();
        _elevationMessage = title.Length > 0
            ? T("\"{0}\" runs as administrator, so LiveAI cannot see your shortcuts there. Run LiveAI as administrator too.", title)
            : T("The app in front runs as administrator, so LiveAI cannot see your shortcuts there. Run LiveAI as administrator too.");
        RevealRequested?.Invoke();
        SetStatus(_elevationMessage, error: true);
        AutoHideRequested?.Invoke(10_000);
    }

    /// <summary>Take the elevation warning away if it is still the message shown.</summary>
    private void DismissElevationWarning()
    {
        if (_elevationMessage is null) return;
        if (StatusIsError && Status == _elevationMessage) SetStatus("");
        _elevationMessage = null;
    }

    // ------------------------------------------------------------------
    // Dictation (hold to talk)

    /// <summary>The microphone button: click to start, click again to send.</summary>
    [RelayCommand]
    private void ToggleDictation()
    {
        if (Dictation == DictationPhase.Idle)
        {
            // A click has no hold, so the short-press cancel does not apply.
            _ = StartDictationAsync(sendOnFinish: false, includeScreenshot: false, initialHeld: TimeSpan.FromSeconds(1));
            _dictationHeld = false;
            _clickDictation = true;
        }
        else
        {
            _clickDictation = false;
            FinishDictation();
        }
    }

    private bool _clickDictation;

    private async Task StartDictationAsync(bool sendOnFinish, bool includeScreenshot, TimeSpan initialHeld = default)
    {
        StopPlayback(announce: false);
        _sendOnFinish = sendOnFinish;
        _includeScreenshot = includeScreenshot;
        if (includeScreenshot) SelectWholeScreenIfNone();
        _dictationHeld = true;
        _clickDictation = false;
        _pressedAt = DateTime.UtcNow - initialHeld;
        if (Dictation != DictationPhase.Idle) return;
        RevealRequested?.Invoke();
        if (PendingProject != null || Session is not { } tab)
        {
            _dictationHeld = false;
            ShowError("Wait for the chat to be ready");
            return;
        }
        var local = _host.UsesLocalRecording;
        if (!local && (RemoteDictation is null || !SelectedChatAccepts(Capability.Dictation)))
        {
            _dictationHeld = false;
            ShowError("This chat site has no voice input");
            return;
        }

        _dictationTabId = tab.Id;
        _startCancel = null;
        _dictationScreenshotAttached = false;
        _dictationScreenshot = null;
        _dictationPicture = null;
        _localDictation = local;
        Dictation = DictationPhase.Starting;
        SetStatus(local ? T("Starting the microphone…") : T("Waiting for the browser to start listening…"));

        byte[]? screenshot = null;
        // Screenshots added with the shortcut are sent instead of a new one.
        if (includeScreenshot && !HasAddedScreenshots(tab.Id) && ScreenshotSource is { } source
            && SelectedChatAccepts(Capability.ImageUpload))
        {
            try { screenshot = await CaptureAsync(source); }
            catch (Exception error)
            {
                Log.Error("Unable to capture the screenshot for dictation", error);
                SetStatus(T("Could not capture screenshot: {0}", error.Message), error: true);
            }
        }
        if (Dictation != DictationPhase.Starting || _dictationTabId != tab.Id) return;
        if (!_dictationHeld && !_clickDictation)
        {
            // Released while the screenshot was being taken.
            Dictation = DictationPhase.Idle;
            _dictationTabId = null;
            SetStatus(T("Dictation cancelled"));
            return;
        }
        _dictationPicture = screenshot;
        if (local)
        {
            _dictationScreenshot = screenshot;
            var cancel = new CancellationTokenSource();
            cancel.Token.Register(() => _host.Dictation.Stop(_host.Settings.SttModel, cancel: true));
            _startCancel = cancel;
            _host.Dictation.Start(_host.Settings.SttModel, _host.Settings.SttInputDevice);
            return;
        }
        _dictationScreenshotAttached = screenshot is not null;
        if (screenshot is not null) ForgetAddedScreenshots(clearInBrowser: false);
        _startCancel = Web!.RequestStartDictation(tab.Id, screenshot);
    }

    private void FinishListening(string tabId)
    {
        if (_localDictation) _host.Dictation.Stop(_host.Settings.SttModel, cancel: false);
        else RemoteDictation?.RequestFinishDictation(tabId);
    }

    private void CancelListening(string tabId)
    {
        if (_localDictation) _host.Dictation.Stop(_host.Settings.SttModel, cancel: true);
        else RemoteDictation?.RequestCancelDictation(tabId);
    }

    private void FinishDictation()
    {
        _dictationHeld = false;
        if (_dictationTabId is not { } tabId || Dictation == DictationPhase.Idle) return;
        if (Dictation == DictationPhase.Starting)
        {
            if (_clickDictation) return;
            // Without a token the screenshot is still being taken; StartDictationAsync
            // sees the release and resets itself.
            if (_startCancel is not { } cancel) return;
            Dictation = DictationPhase.Cancelling;
            cancel.Cancel();
            return;
        }
        if (Dictation != DictationPhase.Listening) return;
        if (DateTime.UtcNow - _pressedAt < ShortHold)
        {
            CancelDictation(tabId, T("Dictation was too short; cancelling…"));
            return;
        }
        Dictation = DictationPhase.Finishing;
        SetStatus(_localDictation ? T("Transcribing…") : T("Finishing dictation…"));
        FinishListening(tabId);
    }

    private void CancelDictation(string tabId, string message)
    {
        Dictation = DictationPhase.Cancelling;
        SetStatus(message);
        CancelListening(tabId);
    }

    private void OnDictationStarted(bool success, string message)
    {
        if (success)
        {
            if (Dictation == DictationPhase.Cancelling && _dictationTabId is { } cancelledTab)
            {
                // Listening began just before the release cancelled it.
                CancelListening(cancelledTab);
                return;
            }
            if (Dictation != DictationPhase.Starting || _dictationTabId is not { } tabId) return;
            Dictation = DictationPhase.Listening;
            _startCancel = null;
            if (!_dictationHeld && !_clickDictation)
            {
                CancelDictation(tabId, T("Dictation was too short; cancelling…"));
                return;
            }
            SetStatus(T(message));
            return;
        }
        ResetDictation();
        ShowError(message);
    }

    private void OnDictationFinished(bool success, string text, string message)
    {
        var wasCancelled = Dictation == DictationPhase.Cancelling || _dictationTabId != Session?.Id;
        var restart = _dictationHeld;
        var heldFor = DateTime.UtcNow - _pressedAt;
        var screenshotAttached = _dictationScreenshotAttached;
        var pendingScreenshot = _dictationScreenshot;
        var attachedPicture = _dictationPicture;
        ResetDictation();
        if (!success)
        {
            _dictationHeld = false;
            ShowError(message);
            return;
        }

        var recognized = text.Trim();
        var effectiveLength = recognized.Count(char.IsLetterOrDigit);
        var tooShort = !wasCancelled && recognized.Length > 0 && effectiveLength < MinVoiceSendCharacters;
        if (wasCancelled) SetStatus(T(message));
        else if (tooShort) SetStatus(T("Voice input must contain at least 2 characters to send"));
        else
        {
            ComposerText = recognized;
            SetStatus(recognized.Length > 0 ? T(message) : T("Nothing was heard"));
        }

        if (_sendOnFinish && !wasCancelled && !restart && effectiveLength >= MinVoiceSendCharacters)
            _ = SendAsync(recognized, fromDictation: true, screenshotAttached, pendingScreenshot, attachedPicture);
        else if (!restart) AutoHideRequested?.Invoke(6_000);

        if (restart) _ = StartDictationAsync(_sendOnFinish, _includeScreenshot, heldFor);
    }

    private void ResetDictation()
    {
        Dictation = DictationPhase.Idle;
        _dictationTabId = null;
        _startCancel = null;
        _dictationScreenshotAttached = false;
        _dictationScreenshot = null;
        _dictationPicture = null;
    }

    // ------------------------------------------------------------------
    // Added screenshots

    [RelayCommand]
    private Task AddScreenshot() => AddScreenshotAsync();

    private async Task AddScreenshotAsync()
    {
        RevealRequested?.Invoke();
        if (PendingProject != null || Session is not { } tab) { ShowError("Wait for the chat to be ready"); return; }
        if (!SelectedChatAccepts(Capability.ImageUpload)) { ShowError("This chat site does not accept screenshots"); return; }
        var source = ScreenshotSource ?? CaptureSources.Skip(1).FirstOrDefault();
        if (source is null) { ShowError("Select a screenshot source first"); return; }
        byte[] screenshot;
        try { screenshot = (await CaptureAsync(source))!; }
        catch (Exception error)
        {
            Log.Error("Unable to capture screenshot to add", error);
            ShowError(T("Could not capture screenshot: {0}", error.Message));
            return;
        }
        if (PendingProject != null || Session != tab) return;
        if (!HasAddedScreenshots(tab.Id)) { _addedScreenshotTabId = tab.Id; AttachedCount = 0; _addedPictures.Clear(); }
        AttachedCount++;
        _addedPictures.Add(screenshot);
        PendingPictures = _addedPictures.Select(DataUrl).ToList();
        _addedScreenshotTimer.Stop();
        _addedScreenshotTimer.Start();
        Log.Info($"Adding screenshot source={source.Key} tab={tab.Id} count={AttachedCount}");
        Web?.RequestAddScreenshot(tab.Id, screenshot);
        // The pictures show above the message box, so no status line is needed.
        SetStatus("");
        AutoHideRequested?.Invoke(4_000);
    }

    private static string DataUrl(byte[] webp) => "data:image/webp;base64," + Convert.ToBase64String(webp);

    private bool HasAddedScreenshots(string tabId) => AttachedCount > 0 && _addedScreenshotTabId == tabId;

    private void ExpireAddedScreenshots()
    {
        if (IsDictating) return; // Check again on the next tick.
        _addedScreenshotTimer.Stop();
        if (_addedScreenshotTabId is null || AttachedCount == 0) return;
        Log.Info($"Clearing {AttachedCount} expired added screenshots");
        ForgetAddedScreenshots(clearInBrowser: true);
        SetStatus(T("Added screenshots expired"));
    }

    [RelayCommand]
    private void ClearAttachments()
    {
        ForgetAddedScreenshots(clearInBrowser: true);
        if (!StatusIsError) SetStatus("");
    }

    /// <summary>Remove one waiting screenshot, by its place among <see cref="PendingPictures"/>.</summary>
    [RelayCommand]
    private void RemovePendingPicture(int index)
    {
        if (_addedScreenshotTabId is not { } tabId || index < 0 || index >= _addedPictures.Count) return;
        if (_addedPictures.Count == 1) { ClearAttachments(); return; }
        // Added screenshots are the last attachments in the page, in the order they were added.
        Web?.RequestRemoveAttachment(tabId, _addedPictures.Count - 1 - index);
        _addedPictures.RemoveAt(index);
        AttachedCount = _addedPictures.Count;
        PendingPictures = _addedPictures.Select(DataUrl).ToList();
    }

    private void ForgetAddedScreenshots(bool clearInBrowser)
    {
        if (clearInBrowser && _addedScreenshotTabId is { } tabId) Web?.RequestClearAttachments(tabId);
        _addedScreenshotTabId = null;
        AttachedCount = 0;
        _addedPictures.Clear();
        PendingPictures = [];
        _addedScreenshotTimer.Stop();
    }

    // ------------------------------------------------------------------
    // Sending and replies

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task Send()
    {
        await SendAsync(ComposerText, fromDictation: false, screenshotAttached: false);
        RestoreFocusRequested?.Invoke();
    }

    private bool CanSend() => PendingProject == null && Session is not null && FollowUp == null
        && !string.IsNullOrWhiteSpace(ComposerText);

    private async Task SendAsync(string text, bool fromDictation, bool screenshotAttached, byte[]? takenScreenshot = null,
        byte[]? attachedPicture = null)
    {
        text = text.Trim();
        if (PendingProject != null || Session is not { } tab) { ShowError("Wait for the chat to be ready"); return; }
        if (text.Length == 0) return;

        byte[]? screenshot = takenScreenshot;
        if (screenshot is not null) screenshotAttached = true;
        var withAdded = HasAddedScreenshots(tab.Id);
        var wantsShot = fromDictation ? _includeScreenshot && !screenshotAttached : !IsLocalChat;
        if (wantsShot && !withAdded && ScreenshotSource is { } source && SelectedChatAccepts(Capability.ImageUpload)
            && (!fromDictation || _includeScreenshot))
        {
            SetStatus(T("Capturing screenshot…"));
            try { screenshot = await CaptureAsync(source); }
            catch (Exception error)
            {
                Log.Error("Unable to capture screenshot", error);
                ShowError(T("Could not capture screenshot: {0}", error.Message));
                return;
            }
        }

        if (PendingProject != null || Session != tab || FollowUp != null) return;
        Log.Info($"Send requested tab={tab.Id} characters={text.Length} screenshot={screenshot is not null}");
        var pictures = new List<byte[]>();
        if (withAdded) pictures.AddRange(_addedPictures);
        if (screenshot is not null) pictures.Add(screenshot);
        else if (screenshotAttached && attachedPicture is not null) pictures.Add(attachedPicture);
        var request = new ChatRequest(tab.Id, text, pictures, UseStagedAttachments: screenshot is null);
        ForgetAddedScreenshots(clearInBrowser: false);
        ComposerText = "";
        StopPlayback(announce: false);
        if (IsReplyPending)
        {
            FollowUp = request;
            InterruptReply();
            return;
        }
        StartReply(request);
    }

    private void StartReply(ChatRequest request)
    {
        ArchiveCurrentExchange();
        if (ConversationTitle == T("New conversation")) ConversationTitle = request.Text.ReplaceLineEndings(" ");
        Prompt = request.Text;
        PromptPictures = request.Pictures.Select(DataUrl).ToList();
        ReplyText = "";
        ReplyHtml = "";
        ReplyActivity = T("Sending…");
        Links.Clear();
        IsReplyPending = true;
        SetStatus(T("Sending…"));
        // Checking the audio.cpp installation walks the filesystem. Do it once per reply.
        _readLocalReply = IsLocalChat && _host.UsesLocalVoice;
        _host.Chat.RequestSend(request);
    }

    private void OnSendFinished(bool success, string message)
    {
        if (success)
        {
            SetStatus(T("Waiting for the reply…"));
            return;
        }
        IsReplyPending = false;
        ReplyActivity = "";
        _readLocalReply = false;
        if (_host.UsesLocalVoice) _host.Voice.Announce(T(message));
        ShowError(message, 8_000);
    }

    private void OnResponseFinished(bool success, string message)
    {
        IsReplyPending = false;
        ReplyActivity = "";
        if (!success && message != "Stopped") { ShowError(message, 8_000); return; }
        SetStatus(success ? "" : T("Reply stopped"));
        if (!IsReading) AutoHideRequested?.Invoke(8_000);
    }

    private void OnReadingFinished(bool success, string message)
    {
        IsReading = false;
        ReadingProgress = success ? 1 : ReadingProgress;
        if (!success && !message.StartsWith("Stopped", StringComparison.Ordinal) && message.Length > 0)
            SetStatus(T(message), error: true);
        if (!IsReplyPending) AutoHideRequested?.Invoke(6_000);
    }

    /// <summary>Stop the reply being written and any voice reading it.</summary>
    [RelayCommand]
    private void Stop()
    {
        Log.Info("Stop requested for the current reply");
        StopPlayback(announce: true);
        if (FollowUp is { } pending)
        {
            FollowUp = null;
            ComposerText = pending.Text;
            if (pending.Pictures.Count > 0 && !HasAddedScreenshots(pending.SessionId))
            {
                _addedScreenshotTabId = pending.SessionId;
                _addedPictures.AddRange(pending.Pictures);
                AttachedCount = _addedPictures.Count;
                PendingPictures = _addedPictures.Select(DataUrl).ToList();
                _addedScreenshotTimer.Start();
                if (!pending.UseStagedAttachments)
                    foreach (var picture in pending.Pictures) Web?.RequestAddScreenshot(pending.SessionId, picture);
            }
        }
        if (IsReplyPending) InterruptReply();
    }

    private void InterruptReply()
    {
        if (_stopping) return;
        _stopping = true;
        ReplyActivity = T("Stopping the previous reply…");
        SetStatus(ReplyActivity);
        _host.Chat.RequestStopReply();
    }

    private void FinishInterruption()
    {
        _stopping = false;
        var request = FollowUp;
        FollowUp = null;
        if (request != null && request.SessionId == Session?.Id && PendingProject == null)
            StartReply(request);
        else OnResponseFinished(false, "Stopped");
    }

    private void StopPlayback(bool announce)
    {
        _readLocalReply = false;
        var wasReading = IsReading;
        _host.Voice.Stop();
        if (wasReading)
        {
            Web?.RequestStopReading();
            IsReading = false;
        }
        if (announce) SetStatus(T("Reply stopped"));
    }

    // ------------------------------------------------------------------
    // Window chrome

    partial void OnIsLockedChanged(bool value) => _host.Store.Update(s => s.WindowLocked = value);
    partial void OnAutoHideChanged(bool value) => _host.Store.Update(s => s.AutoHide = value);

    [RelayCommand] private void OpenSettings() => SettingsRequested?.Invoke();
    [RelayCommand] private void Close() => CloseRequested?.Invoke();
    [RelayCommand] private void OpenLinkItem(ReplyLink link) => OpenLink(link);

    /// <summary>
    /// Fill the overlay with a sample conversation and touch nothing else (no browser, no
    /// shortcuts). Started with --demo, for working on the UI.
    /// </summary>
    public void LoadDemo()
    {
        RefreshCaptureSources();
        IsConnected = true;
        BrowserStatus = "Demo";
        Session = new ChatSession("demo-1", "chatgpt");
        ConversationTitle = "Boss strategy and attack patterns";
        SelectedProject = new ChatProject("demo", "wow forever", "ChatGPT");
        OnPropertyChanged(nameof(HasModelPicker));
        ModelLabel = "GPT-5 · Thinking";
        Prompt = "How do I beat this boss? It keeps one-shotting me in the second phase.";
        ReplyHtml = "<p>In phase two the boss telegraphs its <strong>one-shot slam</strong> by raising both arms for about a second.</p>"
            + "<ol><li><strong>Dodge late</strong>: roll <em>toward</em> the boss just as the arms come down.</li>"
            + "<li>Punish with two light attacks, then back off before the shockwave.</li>"
            + "<li>Keep the <code>Frost Resin</code> buff active; the slam deals fire damage.</li></ol>"
            + "<blockquote><p>Tip: the slam always follows the spinning sweep, so start watching for it then.</p></blockquote>"
            + "<pre data-language=\"text\"><code>Phase 2 loop: sweep → slam → 3s opening</code></pre>";
        Links.Add(new ReplyLink("Boss guide", "https://example.com/guide"));
        Links.Add(new ReplyLink("Frost Resin", "https://example.com/frost-resin"));
        AttachedCount = 1;
        IsReading = true;
        ReadingProgress = 0.42;
        SetStatus(T("Reply complete"));
    }

    public void OpenLink(ReplyLink link) => _host.Platform.Desktop.OpenUrl(link.Url);
}
