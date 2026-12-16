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

### Choose a conversation, project and opening prompt

Click the conversation name in the overlay to open **Recent chats**. Hover over a shortened
title to see the full name. Use **New chat** to start a separate conversation.

- **Project** lets you search by name. Switching projects opens the latest chat or an
  empty draft if there are no chats. This doesn't send an opening prompt. LiveAI uses
  the latest activity time when available and otherwise follows the order in the
  project's chat list. The selection also filters **Recent chats** and sets where
  **New chat** opens. Choose **None** to clear the filter and keep the current chat open.
- **Codex Desktop** distinguishes ChatGPT projects from local Codex workspaces, even when
  they have the same name. The project must be accessible in the desktop sidebar to start a chat.
  ChatGPT web lists projects from the sidebar. If a project has no visible chat links, LiveAI
  checks its page in a temporary background tab. Gemini offers **None**.
- **Prompt** sets the opening instructions for the next conversation you start or reopen.
  **None** skips the opening message. The **Default** prompt asks the assistant to interpret
  dictation errors using context and screenshots and to give a short spoken summary before
  charts, images, tables or code.

LiveAI sends the opening prompt separately without a screenshot and hides the setup exchange
from the overlay and read-aloud. Browser mode starts a fresh chat at launch after sign-in.
Connecting or reconnecting to Codex Desktop leaves the open conversation untouched.

When you reopen a chat, LiveAI skips a prompt it finds in loaded user messages or its saved
record. Renaming a prompt or changing spacing does not resend it. Editing the instructions
makes it a new prompt. LiveAI stores conversation IDs, prompt names and text fingerprints in
`chat-prompts.json` for web chats and `desktop-prompts.json` for desktop threads with stable IDs.
Without a saved record it can only check messages the provider loads.

In **Settings → Prompts**, choose **Add prompt** to make an editable copy. **Default** and
**None** are read-only. Changes save automatically. English and Simplified Chinese each have
their own list and selection in `config.json` under `prompts`. Switch the app language in
**Settings → General** to edit the other list.

If the game runs as administrator, Windows hides its key presses from normal apps; run LiveAI
as administrator too (LiveAI warns when this happens).

### Use Codex Desktop on Windows

1. Open the signed-in ChatGPT desktop app. Choose **ChatGPT** for a cloud project or
   **Codex** for a local workspace, then open the chat you want to use.
2. In LiveAI, open **Settings → Chat and browser** and set **Chat provider** to
   **Codex Desktop**. The page becomes **Chat**. Choose **Connect to Codex Desktop**
   and check for **Connected** and the intended chat title. LiveAI reconnects at launch.
3. Choose **Prompt** and **Project** in the overlay. Click the conversation name
   to reopen a chat or choose **New chat**. After navigating manually, use
   **Connect to the current desktop chat** in the conversation menu.
4. Pick a **Model** in Settings or the overlay. For an open chat, LiveAI reads the
   desktop model menu. Background Codex threads use the models advertised by the
   connected session for text prompts. If the session omits the list, LiveAI reads
   the visible models from Codex's local cache. Open ChatGPT threads in the desktop window
   before changing their model.
5. Type a prompt or use local dictation. To use the desktop microphone instead,
   enable **Use Codex Desktop dictation** under **Chat** or **Recording**. Allow
   microphone access in Codex Desktop and open the selected chat with an empty draft.
   Use the mic button to transcribe into LiveAI for review or hold a talk shortcut
   and release to send. Desktop dictation can briefly activate the desktop window.
6. To include screenshots, open the target
   conversation in the desktop window and leave the composer empty. Select a capture
   source, then use the camera button or **Right Shift** to add screenshots before
   sending a prompt. **Right Alt** includes a screenshot with dictation by default.
   Typed desktop prompts capture nothing automatically.

**Following Codex Desktop.** When connected to the open desktop chat, LiveAI follows
conversation switches while idle. It waits for dictation, active replies, speech
and staged screenshots. Switching this way sends no opening prompt. A message
interrupted by a switch is never automatically resent. Selecting an MCP thread
from Recent chats keeps it pinned until you reconnect to the current desktop chat.

**Formatted replies.** Expand the overlay to see headings, emphasis, lists, tables,
links and code blocks in live replies and history. MCP supplies the original
Markdown when available. When attaching to an existing desktop chat, LiveAI reads
the text styles, headings, lists and tables exposed by Windows accessibility.
Use the wrap and copy buttons on a code card, including single-line samples.
Formatting that Codex omits from accessibility may be lost. Subtitles and local
speech use plain text.
Markdown images appear as links and open only when clicked.

**Background text and history.** When launched inside a Codex Desktop session that
provides its bundled `codex-app-tools` MCP server, runtime and connection, LiveAI
lists recent ChatGPT and local Codex threads by project. It requests up to 50 per
page and checks older pages when needed to find a workspace's latest thread.
It loads up to 10 turns when opening a thread. An **MCP** label means text
goes directly to the selected thread ID. The desktop window can stay on another
conversation. History can lag behind the desktop view. Stop ends LiveAI's wait
for an MCP response and the desktop app may continue generating.

**Windows controls.** An ordinary Windows launch generally lacks the inherited
connection. LiveAI then uses the open chat and visible sidebar through Windows
accessibility. This also handles new chats and image messages, since the bundled
send tool only accepts text. For an MCP image send, LiveAI checks the open chat
against the selected thread and its latest messages. If they disagree, wait for
history to sync, open the intended chat, then refresh. Keep the app running.
Neither path launches the Codex CLI or stores account credentials.

LiveAI temporarily puts WebP file paths and then prompt text on the Windows
clipboard and invokes **Edit → Paste** inside the target window. It checks the
attachments before sending and removes the temporary files after submission
or failure. It attempts to restore the previous clipboard unless you copied
something else. Clipboard managers may see temporary data. Unsupported formats
or a busy clipboard can prevent a send. Check for an unsent draft after errors.
LiveAI avoids activating the window during these actions, though Windows and
app updates can affect focus and accessibility. English controls and Chinese
chat titles were tested.

The desktop app manages project context, memory, model and permissions. Review
any approval requests there. Website speech controls are available in browser mode.

## Building

Requires the .NET 10 SDK. Browser mode uses Chrome or Edge.

```powershell
dotnet build LiveAI.slnx
dotnet test tests/LiveAI.Tests
dotnet run --project src/LiveAI.App
```

### Testing a live chat

Close LiveAI first so its signed-in browser profile is available. The opt-in test starts
a new conversation, sends a random test label, and checks that an immediate follow-up
returns the same label. It sends two text messages and leaves the chat in the site's history.

```powershell
$env:LIVEAI_LIVE_CHAT = 'chatgpt'  # or 'gemini'
try { dotnet test tests/LiveAI.Tests --filter FullyQualifiedName~LiveChatCheck }
finally { Remove-Item Env:LIVEAI_LIVE_CHAT }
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

`tools/build-release.ps1` builds everything a release carries into `dist\`. It needs Inno Setup 6
unless you pass `-SkipSetup`.

```powershell
./tools/build-release.ps1 -Version 0.1.1
```

| File | What it is |
| --- | --- |
| `LiveAI-v<ver>-setup.exe` | The installer, for a new install or an upgrade |
| `LiveAI-v<ver>-full.zip` | The whole app: a portable copy, and what an update reads from |
| `LiveAI-v<ver>-files.json` | Every file of this version with its hash |
| `SHA256SUMS.txt` | Hashes of the files above |

There is no separate update package, and a release is built without looking at the one before it.

Add a `## vX.Y.Z` section to `CHANGELOG.md` and push the matching tag: `.github/workflows/build.yml`
builds the packages, writes the release notes from that section, and publishes the release. Any other
push only builds and tests.

### Updating in place

LiveAI updates itself from **Settings → About → Updates**, and it does not download the package to do
it. A zip keeps an index of its contents at the end and compresses every file on its own, so the
updater reads the index with one HTTP range request, compares the file list inside the package with
the installed files by hash, and fetches only the files that differ — neighbours in one request, six
at a time. Whatever version is installed, the newest release alone is enough: an update costs what
actually changed, not what a chain of releases changed. Updating LiveAI 0.1.0 to 0.1.1 above fetches
about **1.2 MB of a 140 MB package**.

It downloads the whole package instead when the server ignores range requests, when so much changed
that fetching it piece by piece saves nothing, or when anything about the package does not add up.
Every fetched file is checked against its hash from the package's own file list.

Files are swapped while the app runs — each one is moved aside to `*.old` and deleted on the next
start — and a failure anywhere undoes the whole update. Settings, logs and the browser profile live in
`%APPDATA%\LiveAI` and are never touched.

With a Mirror酱 CDK entered in the same place, updates come from [Mirror酱](https://mirrorchyan.com)
instead, which is reachable from China; GitHub takes over whenever the mirror cannot be reached. When
the mirror offers an incremental package of its own, that is downloaded as it comes; until it has
built one, its copy of the full package is range-read just like GitHub's.

Publishing a stable release uploads its installer and full package to the mirror and syncs the release
notes, from `.github/workflows/mirrorchyan_release.yml` and `mirrorchyan_release_note.yml`. Both need
the `MirrorChyanUploadToken` Actions secret; without it they fail and the GitHub release is unaffected.

To try the mirror against the real API, put a CDK in `mirror-cdk.local.txt` in the repository root —
one key per line, gitignored — or in `LIVEAI_MIRROR_CDK`, and run `dotnet test --filter MirrorCdkCheck
-l "console;verbosity=detailed"`. It skips without one. Each query that carries a CDK counts against
that key's daily downloads.

## Architecture

```
src/
  LiveAI.Core               net10.0, no OS-specific code
    Chat/                   IChatBackend, browser providers, desktop chat worker and control parsing
    Updates/                In-app update: GitHub and Mirror酱 sources, range reads, applying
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

**Chat backends.** The overlay sends a `ChatRequest` to the active `IChatBackend`.
History, model selection and web composer features are optional interfaces.
`DesktopChatBackend` serializes calls to the optional `ICodexAppTools` MCP client
and `IDesktopChatWindow`. The Windows implementation uses UI Automation,
Microsoft Active Accessibility and temporary clipboard transfers.

**Threads.** `ChatBrowser` runs every page operation on one worker loop and reports back through
events; the view models post them to the UI thread. Hotkeys are polled on their own thread.

**Platform layer.** Everything OS-specific sits behind interfaces in
`LiveAI.Core/Platform`, bundled as `PlatformServices`:

| Interface | Windows implementation |
| --- | --- |
| `IHotkeyService` | `GetAsyncKeyState` polling every 25 ms (no keyboard hook, so games keep every key); 300 ms hold delay; add-screenshot fires on a lone tap |
| `IScreenCapture` | GDI `BitBlt` / `PrintWindow` with the cursor drawn in, scaled to 1920 px, lossless WebP via SkiaSharp |
| `IAudioOutput` | WASAPI through NAudio |
| `IMicrophone` | Local microphone input for sherpa-onnx |
| `IDesktopChatWindow` | Desktop chat accessibility tree and actions |
| `IDesktopIntegration` | Focus restore, capture exclusion, elevation check, Chrome/Edge discovery, Run key |

### Adding macOS or Linux

1. Add `src/LiveAI.Platform.MacOS` (or `.Linux`) implementing the platform interfaces. Likely choices:
   - Hotkeys: `CGEventSourceKeyState` on macOS, or evdev / X11 on Linux.
   - Screen capture: ScreenCaptureKit on macOS, or PipeWire / X11 on Linux.
   - Audio output: CoreAudio, or PulseAudio through a cross-platform library.
2. Pick the implementation in `Program.cs` where `App.PlatformFactory` is set.
3. Change `LiveAI.App`'s target framework from `net10.0-windows…` to a multi-target with
   per-OS project references.

Core and the UI need no changes. `AppPaths` already uses each OS's conventional config folder,
and `AudioCppInstallation` already looks for `audiocpp_server` without `.exe`.

## Not ported yet

- HDR tone mapping of screenshots (the Python app used Desktop Duplication on HDR monitors).
  GDI capture clips HDR highlights.
- Pet downloads from the web; add pets by copying them into the pets folder instead.
