using Microsoft.Playwright;

namespace LiveAI.Core.Chat;

/// <summary>
/// Drives one chat website. Add a site by implementing this and registering it in
/// <see cref="ChatProviders"/>. Methods run on the browser worker; cancellation means the
/// user let go of the key or the app is closing.
/// </summary>
public interface IChatProvider
{
    string Id { get; }
    string DisplayName { get; }
    string HomeUrl { get; }
    Capability Capabilities { get; }

    bool MatchesUrl(string url);
    /// <summary>True or false when known; null while the page cannot tell yet.</summary>
    Task<bool?> IsLoggedInAsync(IPage page);

    Task<string?> TurnMarkerAsync(IPage page);
    Task<bool> IsGeneratingAsync(IPage page);
    Task<bool> StopGeneratingAsync(IPage page);
    Task<string> UsageLimitMessageAsync(IPage page);
    Task<bool> DismissBlockingPopupAsync(IPage page);

    Task SendAsync(IPage page, string text, byte[]? screenshotWebp, bool preserveAttachments, CancellationToken ct);
    Task<ResponseSnapshot> ResponseSnapshotAsync(IPage page, string? turnMarkerBefore);
    bool IsThinkingStatus(string status);

    Task<string> ReadComposerTextAsync(IPage page);
    Task SetComposerTextAsync(IPage page, string text);
    Task ClearComposerAsync(IPage page);

    Task ClearAttachmentsAsync(IPage page);
    /// <summary>Remove one attachment, counted from the last one (0 is the last).</summary>
    Task RemoveAttachmentAsync(IPage page, int fromEnd);
    Task PasteScreenshotAsync(IPage page, byte[] webp);
    /// <summary>Paste and wait until the site accepted the image; returns the attempts used.</summary>
    Task<int> UploadScreenshotAsync(IPage page, byte[] webp, bool preserve = false, int attempts = 3);
    Task WaitForScreenshotAttachmentAsync(IPage page, CancellationToken ct);

    Task<bool> CancelExistingDictationAsync(IPage page, CancellationToken ct);
    Task StartDictationAsync(IPage page, CancellationToken ct);
    Task<string> FinishDictationAsync(IPage page, string initialText, CancellationToken ct);
    Task<string> CancelDictationAsync(IPage page, string initialText, CancellationToken ct);

    Task<bool> ClickReadAloudAsync(IPage page);

    Task<Destinations> ListDestinationsAsync(IPage page);
    Task OpenDestinationAsync(IPage page, string url);
    /// <summary>Whether the address is an existing conversation (rather than a new chat or a project page).</summary>
    bool IsConversationUrl(string url);
    /// <summary>The messages of the open conversation, oldest first; empty when there are none (yet).</summary>
    Task<IReadOnlyList<ChatMessage>> ReadHistoryAsync(IPage page);
    Task<ModelPickerState> ListModelOptionsAsync(IPage page);
    Task<ModelPickerState> SelectModelAsync(IPage page, string modelId, string thinkingId);
}
