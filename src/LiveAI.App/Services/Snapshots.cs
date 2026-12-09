using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LiveAI.App.Views;
using LiveAI.Core.Diagnostics;
using LiveAI.Core.Localization;

namespace LiveAI.App.Services;

/// <summary>
/// Renders the overlay and every settings page to PNG files without putting anything on
/// screen (windows open far off-screen). Run with --demo --snapshot &lt;folder&gt; to review the UI.
/// </summary>
public static class Snapshots
{
    private static readonly string[] Pages = ["general", "shortcuts", "chat", "screenshots", "recording", "reading", "pet", "about"];

    public static async Task RenderAsync(string folder, OverlayWindow overlay, Func<SettingsWindow> openSettings, bool exitAfter, Action exit)
    {
        Directory.CreateDirectory(folder);
        try
        {
            foreach (var language in new[] { "en", "zh" })
            {
                Localizer.Instance.SetLanguage(language);
                await Settle();
                Save(overlay, Path.Combine(folder, $"overlay-{language}.png"));
                if (language == "en")
                {
                    if (await overlay.OpenChatsMenuAsync() is { } menu) Save(menu, Path.Combine(folder, "overlay-chats-menu-en.png"));
                    overlay.CloseChatsMenu();
                    var dialog = new CloseChoiceWindow { WindowStartupLocation = WindowStartupLocation.Manual, ShowActivated = false };
                    dialog.Position = new PixelPoint(-30000, -30000);
                    dialog.Show();
                    await Settle();
                    Save(dialog, Path.Combine(folder, "close-dialog-en.png"));
                    dialog.Close();
                }
                var settings = openSettings();
                settings.Position = new PixelPoint(-30000, -30000);
                foreach (var page in Pages)
                {
                    settings.ShowPage(page);
                    await Settle();
                    Save(settings, Path.Combine(folder, $"settings-{page}-{language}.png"));
                    if (language == "zh") break; // One Chinese page is enough to check the fonts.
                }
                if (exitAfter || language == "en") settings.Close();
            }
            Localizer.Instance.SetLanguage("en");
            Log.Info($"Snapshots written to {folder}");
        }
        catch (Exception error) { Log.Error("Snapshot failed", error); }
        if (exitAfter) exit();
    }

    private static async Task Settle()
    {
        // Let bindings, layout and the first animation frames run.
        for (var i = 0; i < 6; i++) await Task.Delay(120);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }

    private static void Save(Visual visual, string path)
    {
        // One image pixel per device-independent pixel keeps the files small and easy to compare.
        var size = new PixelSize((int)Math.Ceiling(visual.Bounds.Width), (int)Math.Ceiling(visual.Bounds.Height));
        if (size.Width <= 0 || size.Height <= 0) return;
        using var bitmap = new RenderTargetBitmap(size, new Vector(96, 96));
        bitmap.Render(visual);
#pragma warning disable CS0618 // The replacement overload needs encoder options we do not use.
        bitmap.Save(path);
#pragma warning restore CS0618
    }
}
