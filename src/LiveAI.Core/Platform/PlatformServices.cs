namespace LiveAI.Core.Platform;

/// <summary>
/// The OS-specific services an app head supplies. The Windows head builds this from
/// LiveAI.Platform.Windows; a future macOS or Linux head supplies its own.
/// </summary>
public sealed record PlatformServices(
    IHotkeyService Hotkeys,
    IScreenCapture Capture,
    IAudioOutput Audio,
    IDesktopIntegration Desktop,
    IMicrophone Microphone,
    Func<Chat.IDesktopChatWindow> CreateDesktopChat);
