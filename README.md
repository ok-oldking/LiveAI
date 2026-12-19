# LiveAI

Ask ChatGPT, Gemini, Codex or Claude Code about what is on your screen without leaving your game.
Hold a key, speak and release. LiveAI sends your words with an optional screenshot, shows the
reply in a small overlay and can read it aloud.

This is the .NET / Avalonia rewrite of the Python app (`live-gpt`). It runs on Windows today
and is organised so macOS and Linux can be added without touching the chat logic.

## Using it

| Shortcut (default) | What it does |
| --- | --- |
| Hold **Right Alt** | Talk; on release your words are sent with a screenshot |
| Hold **Right Ctrl** | Talk; only your words are sent |
| Tap **Right Shift** | Add a screenshot to the next message (expires after a minute) |

While a reply is in progress, type a follow-up to switch **Stop** to **Send**.
Press **Enter** or click **Send** to interrupt the reply and send the new message in the
same chat. The partial reply stays in the overlay. Clear the text to bring **Stop** back.

In **Settings → Recording**, choose a model and click **Download** once. A check mark
means the model is installed. You only need one.

| Dictation | Model | Download |
| --- | --- | ---: |
| Mandarin and English, including both in one sentence | X-ASR INT8 (default) | 168 MiB |
| Mandarin only | Paraformer | 213 MiB |
| English, prioritize accuracy | Parakeet 0.6B v2 | 631 MiB |
| English, prioritize speed | Parakeet 110M | 437 MiB |

Saved SenseVoice Small selections now use X-ASR. Saved Zipformer CTC selections now use
Paraformer. Download the replacement model if it has no check mark. NeMo Conformer
remains available while selected.

In **Settings → Reading aloud**, new profiles use **Windows native** when Windows
provides a speech voice. Pick an installed voice by language and click **Test the voice**.
If Windows speech is unavailable, LiveAI uses the chat site's reader or leaves automatic
reading off for Codex and Claude Code. Existing reader selections are preserved.

For replies that mix Mandarin and English, choose **sherpa-onnx · Kokoro INT8** and
click **Download** once (168 MiB). It runs offline on the CPU. Try speaker IDs 0–102
with the bilingual preview. **audio.cpp** remains available for voice cloning.

**Recording** and **Reading aloud** share one **Download from** preference for sherpa-onnx.
Choose ModelScope, Hugging Face or hf-mirror in either place. The default is ModelScope
for Simplified Chinese and Hugging Face otherwise. If a source lacks a file or fails
verification, LiveAI tries the other sources and checks each file's SHA-256 before installation.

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
- **Codex** and **Claude Code** offer a local project named after the selected prompt.
  They also list local workspace folders with saved chats. Hover over a project to see its path.
  ChatGPT web lists projects from the sidebar. If a project has no visible chat links, LiveAI
  checks its page in a temporary background tab. Gemini offers **None**.
- **Prompt** sets the opening instructions for the next conversation you start or reopen.
  **None** skips the opening message. The **Default** prompt asks the assistant to interpret
  dictation errors using context and screenshots and to give a short spoken summary before
  charts, images, tables or code.

LiveAI sends the opening prompt separately without a screenshot and hides the setup exchange
from the overlay and read-aloud. Browser mode starts a fresh chat at launch after sign-in.
Codex and Claude Code each remember their last saved chat. Opening an existing local chat sends nothing.

When you reopen a chat, LiveAI skips a prompt it finds in loaded user messages or its saved
record. Renaming a prompt or changing spacing does not resend it. Editing the instructions
makes it a new prompt. LiveAI stores conversation IDs, prompt names and text fingerprints in
`chat-prompts.json` for web chats.
Without a saved record it can only check messages the provider loads.

In **Settings → Prompts**, choose **Add prompt** to make an editable copy. **Default** and
**None** are read-only. Changes save automatically. English and Simplified Chinese each have
their own list and selection in `config.json` under `prompts`. Switch the app language in
**Settings → General** to edit the other list.

If the game runs as administrator, Windows hides its key presses from normal apps; run LiveAI
as administrator too (LiveAI warns when this happens).

### Start a LiveAI project chat

In Codex or Claude Code, choose **Prompt**, then **New chat**. LiveAI creates or reuses
`liveai-{prompt_name}`. For example, **Game guide** opens a new conversation in
`liveai-Game guide`. If you have no saved chats, you can simply ask your first question.
LiveAI sends the selected instructions once before that question. Changing the prompt
leaves the current conversation alone. A workspace you explicitly pick outside LiveAI's
projects takes precedence until you clear the project selection.

Codex registers a local project with the app server when supported. Older versions
use the workspace folder alone. Claude Code groups sessions by that same folder under
`projects` in LiveAI's settings directory. Each provider keeps its own chat history.
These projects are local to this computer. LiveAI doesn't create cloud projects in
ChatGPT or Claude.ai. With **Prompt → None**, LiveAI skips setup and uses the current
folder or the original **LiveAI** folder if there's no current project.

In C#, use the active `ILocalChatBackend` and the current `ChatSession` to start a chat
with a one-time custom prompt. This leaves the prompt selected in the overlay unchanged.

```csharp
var prompt = new ChatPrompt("guide", "Game guide", "Give one hint at a time. For now, reply Ready.");
backend.OpenProjectChat(session.Id, backend.LiveAIProject(prompt), prompt);
```

### Use Codex

LiveAI works with the local Codex chats that Codex Desktop and the Codex CLI share.
It runs `codex app-server` from the Codex CLI, so install the CLI and make sure `codex` is on PATH.

1. In **Settings → Chat and browser**, set **Chat provider** to **Codex**. The page becomes **Chat**.
2. Choose **Prompt** and **New chat** in the overlay, or click the conversation name
   to reopen a chat. LiveAI loads the last 10 turns of a chat.
3. Type a prompt or hold a talk shortcut. Speech is always recognized on this PC.
   Add screenshots with the camera button or **Right Shift**; typed prompts capture nothing automatically.
4. **Model** in the overlay applies to new chats and to messages LiveAI answers itself.

**Who answers.** LiveAI adds each message to the chat's Codex queue. If the chat is open in
Codex Desktop, Desktop answers it without coming to the front. LiveAI shows progress notes
and the final answer as Desktop saves them. Desktop may show its own notification.
LiveAI streams text directly for chats loaded in its own app server. For other chats, it
gives Desktop two seconds to pick up the message before trying to start the reply itself.
Stop withdraws a message that hasn't started, or stops a reply LiveAI is writing. It can't
stop a reply Codex Desktop is writing. In that case LiveAI stops following the old reply
and adds the new message to Desktop's queue. LiveAI declines any approval request in replies it writes,
so review approvals in Codex Desktop.

**Read aloud.** With a local voice selected, LiveAI skips tables and code blocks and reads the surrounding text.
For streamed replies, LiveAI waits for a paragraph or message to finish so it can recognize
tables and formatting. For Desktop replies, speech can begin when Desktop saves the first message.
Streaming voice models can start playing before the first sentence finishes synthesizing.

**Formatted replies.** Expand the overlay to see headings, emphasis, lists, tables,
links and code blocks. Subtitles and local speech use plain text.
Markdown images appear as links and open only when clicked.

The queue API is experimental in the Codex CLI, so a Codex update may change it.

### Use Claude Code

1. Sign in to Claude Code. LiveAI can use the
   native `claude.exe` on PATH, the one in `~/.local/bin`, or the copy bundled with Claude Desktop
   on Windows. No separate SDK is required.
2. Choose **Claude Code** under **Settings → Chat and browser → Chat provider**. In the overlay,
   choose **Prompt** and **New chat**, or open **Recent chats**. The list includes local
   Claude Code CLI and Desktop **Code** sessions. Regular Claude Chat and cloud sessions are separate.
3. Under **Recording**, download a local speech model if needed. Hold **Right Ctrl** for speech
   alone or **Right Alt** to include a screenshot. Only the transcript and any requested images
   go to Claude. Typed messages include images only when you add them.
4. Leave **Model** on **Claude Code** to use the CLI default or choose an available model family.

LiveAI starts a hidden Claude Code process for each turn with tools and customizations disabled.
It uses the original working directory and session ID. **Stop** ends only LiveAI's process.
The overlay shows up to ten recent turns. An open Desktop tab may keep showing an older view.
LiveAI checks for busy sessions, but avoid sending from two apps at once in the same chat.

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

To test Claude Code, set `LIVEAI_CLAUDE_TEST_CHAT` to a dedicated local Code session UUID
for the test command. The check sends a synthetic green image and a follow-up to that session.

```powershell
dotnet test tests/LiveAI.Tests --filter FullyQualifiedName~ClaudeCodeCheck --environment "LIVEAI_CLAUDE_TEST_CHAT=<uuid>"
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

Tests skip live release checks by default, even with a saved CDK. Each Mirror酱 query with a CDK
counts against its daily download quota. To run a live check, opt in for that command only.

- Mirror酱 uses `dotnet test --filter MirrorCdkCheck --environment LIVEAI_LIVE_MIRROR=1`. Supply a
  CDK in `LIVEAI_MIRROR_CDK` or `mirror-cdk.local.txt` in the repository root (gitignored, one key per line).
- GitHub uses `dotnet test --filter LiveReleaseCheck --environment LIVEAI_LIVE=1`.

The end-to-end upgrade tests also require `LIVEAI_LIVE_FROM` set to an older release tag. Both
download that release from GitHub, so the mirror upgrade requires both opt-ins.

## Architecture

```
src/
  LiveAI.Core               net10.0, no OS-specific code
    Chat/                   IChatBackend, browser providers, Codex and Claude Code backends
    Updates/                In-app update: GitHub and Mirror酱 sources, range reads, applying
    Voice/                  sherpa-onnx recognition and synthesis, audio.cpp server, streaming LocalVoice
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
`CodexAppServerBackend` talks JSON-RPC to `codex app-server` over stdio and runs its
calls on one worker loop. `ClaudeCodeBackend` reads local session metadata and transcripts,
then exchanges newline-delimited JSON with `claude -p` over stdio. It keeps opening prompt
fingerprints and names in `claude-prompts.json`.

**Threads.** `ChatBrowser` runs every page operation on one worker loop and reports back through
events; the view models post them to the UI thread. Hotkeys are polled on their own thread.

**Platform layer.** Everything OS-specific sits behind interfaces in
`LiveAI.Core/Platform`, bundled as `PlatformServices`:

| Interface | Windows implementation |
| --- | --- |
| `IHotkeyService` | `GetAsyncKeyState` polling every 25 ms (no keyboard hook, so games keep every key); 300 ms hold delay; add-screenshot fires on a lone tap |
| `IScreenCapture` | GDI `BitBlt` / `PrintWindow` with the cursor drawn in, scaled to 1920 px, lossless WebP via SkiaSharp |
| `IAudioOutput` | WASAPI through NAudio |
| `ISystemVoice` | Windows.Media.SpeechSynthesis |
| `IMicrophone` | Local microphone input for sherpa-onnx |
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
