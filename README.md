# LiveAI

Ask ChatGPT or Gemini about what is on your screen without leaving your game. Hold a key,
speak, and release: LiveAI sends your words with a screenshot to the chat site in a browser
window, shows the reply in a small overlay, and can read it aloud.

This is the .NET / Avalonia rewrite of the Python app (`live-gpt`). It runs on Windows today
and is organised so macOS and Linux can be added without touching the chat logic.

## Using it

| Shortcut (default) | What it does |
| --- | --- |
| Hold **Right Alt** | Talk; on release your words are sent with a screenshot |
| Hold **Right Ctrl** | Talk; only your words are sent |
| Tap **Right Shift** | Add a screenshot to the next message (expires after a minute) |

On first start the settings window opens on **Chat and browser**: show the browser, sign in to
ChatGPT or Gemini once, and you are set. Settings from the Python app
(`%APPDATA%\Live GPT\config.json`) and its browser profile, with your ChatGPT and Gemini
sign-ins, are imported automatically on first start (close Live GPT first so its browser profile
is not in use).

If the game runs as administrator, Windows hides its key presses from normal apps; run LiveAI
as administrator too (LiveAI warns when this happens).

## Building

Requires the .NET 10 SDK and Chrome or Edge.

```powershell
dotnet build LiveAI.slnx
dotnet test tests/LiveAI.Tests
dotnet run --project src/LiveAI.App
```

### Working on the UI

| Option | Effect |
| --- | --- |
| `--demo` | Fill the overlay with a sample conversation; no browser and no shortcuts |
| `--snapshot <folder>` | Render the overlay and every settings page (English and Chinese) to PNG, off-screen, then exit (`--keep` stays open) |
| `--config-dir <folder>` | Use a separate settings folder |
| `--minimized` | Start in the tray (used by Start with Windows) |

```powershell
dotnet run --project src/LiveAI.App -- --snapshot shots --config-dir demo-config
```

## Releasing

`tools/build-release.ps1` builds everything a release carries into `dist\`. It needs 7-Zip, and Inno
Setup 6 unless you pass `-SkipSetup`.

```powershell
./tools/build-release.ps1 -Version 0.1.1 -BaseManifest dist-previous/LiveAI-v0.1.0-files.json
```

| File | What it is |
| --- | --- |
| `LiveAI-v<ver>-setup.exe` | The installer, for a new install or an upgrade |
| `LiveAI-v<ver>-update.7z` | Only the files that changed since the previous release — what the in-app updater downloads |
| `LiveAI-v<ver>-full.7z` | The whole app: a portable copy, and the updater's fallback |
| `LiveAI-v<ver>-files.json` | Every file of this version with its hash; the next release diffs against it |
| `SHA256SUMS.txt` | Hashes of the files above |

Add a `## vX.Y.Z` section to `CHANGELOG.md` and push the matching tag: `.github/workflows/build.yml`
builds the packages, writes the release notes from that section, and publishes the release. The build
downloads the previous release's `files.json` to work out what changed, so a typical update package is
a few hundred KB against a 100 MB app. Any other push only builds and tests.

### Updating in place

LiveAI updates itself from **Settings → About → Updates**. It takes the small update package and checks
every file the package does not contain against the installed copy by hash, so skipping releases is
safe: when one does not match, it downloads the full package instead. Files are swapped while the app
runs — each one is moved aside to `*.old` and deleted on the next start — and a failure anywhere undoes
the whole update. Settings, logs and the browser profile live in `%APPDATA%\LiveAI` and are never touched.

With a Mirror酱 CDK entered in the same place, updates come from
[Mirror酱](https://mirrorchyan.com) instead, which is reachable from China; GitHub takes over whenever
the mirror cannot be reached. Uploading releases *to* the mirror is not switched on yet — see
`.github/workflows/mirrorchyan_release.yml`.

## Architecture

```
src/
  LiveAI.Core               net10.0, no OS-specific code
    Chat/                   ChatGPT and Gemini drivers (Playwright), ChatBrowser worker, page scripts
    Updates/                In-app update: GitHub and Mirror酱 sources, file manifests, applying
    Voice/                  audio.cpp server, streaming LocalVoice, sentence splitting, TTS text cleanup
    Configuration/          AppSettings (same snake_case keys as the Python config.json)
    Localization/           English source strings, Simplified Chinese catalog
    Pets/                   Codex-format pets (pet.json + 1536-px sprite sheet)
    Platform/               Interfaces each OS implements
  LiveAI.Platform.Windows   Win32 implementations
  LiveAI.App                Avalonia UI: overlay, settings, tray, controls
tests/LiveAI.Tests          xunit tests for Core
assets/pets                 Bundled pets, copied next to the executable
```

**Threads.** `ChatBrowser` runs every page operation on one worker loop and reports back through
events; the view models post them to the UI thread. Hotkeys are polled on their own thread.

**Platform layer.** Everything OS-specific sits behind four interfaces in
`LiveAI.Core/Platform`, bundled as `PlatformServices`:

| Interface | Windows implementation |
| --- | --- |
| `IHotkeyService` | `GetAsyncKeyState` polling every 25 ms (no keyboard hook, so games keep every key); 300 ms hold delay; add-screenshot fires on a lone tap |
| `IScreenCapture` | GDI `BitBlt` / `PrintWindow` with the cursor drawn in, scaled to 1920 px, lossless WebP via SkiaSharp |
| `IAudioOutput` | WASAPI through NAudio |
| `IDesktopIntegration` | Focus restore, capture exclusion, elevation check, Chrome/Edge discovery, Run key |

### Adding macOS or Linux

1. Add `src/LiveAI.Platform.MacOS` (or `.Linux`) implementing the four interfaces. Likely choices:
   - Hotkeys: `CGEventSourceKeyState` on macOS, or evdev / X11 on Linux.
   - Screen capture: ScreenCaptureKit on macOS, or PipeWire / X11 on Linux.
   - Audio output: CoreAudio, or PulseAudio through a cross-platform library.
2. Pick the implementation in `Program.cs` where `App.PlatformFactory` is set.
3. Change `LiveAI.App`'s target framework from `net10.0-windows…` to a multi-target with
   per-OS project references.

Core and the UI need no changes. `AppPaths` already uses each OS's conventional config folder,
and `AudioCppInstallation` already looks for `audiocpp_server` without `.exe`.

## Not ported yet

- Local speech recognition (the Python app's sherpa-onnx option). Voice input uses the chat
  site's own dictation, so a saved `recording_backend: sherpa` falls back to it.
- HDR tone mapping of screenshots (the Python app used Desktop Duplication on HDR monitors).
  GDI capture clips HDR highlights.
- Pet downloads from the web; add pets by copying them into the pets folder instead.
