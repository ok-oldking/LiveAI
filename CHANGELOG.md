# Changelog

The in-app updater shows the sections below for every version newer than the one installed, so each
release needs a `## vX.Y.Z` heading here before it is tagged.

## v0.1.3

- Use Codex or Claude Code from the overlay with local speech recognition, streaming replies,
  screenshots and recent chats. Choose a prompt and start a new chat to reuse its local
  `liveai-{prompt_name}` project.
- Send a follow-up while the assistant is replying. When you start typing, the Stop button
  changes to Send.
- Local read-aloud skips tables and code blocks. Fixed repeated speech as Codex replies stream in.
- Switching Codex projects clears the previous conversation from the overlay before showing
  the selected project's latest chat or an empty draft.
- Preview and remove screenshots before sending, zoom in on pictures, and copy code blocks
  directly from replies.
- Choose opening prompts separately for English and Simplified Chinese, and search for projects
  from the overlay.

## v0.1.2

- Updating through Mirror酱 downloaded the whole package instead of reading the changed files out of
  it: the mirror's download links carry no file name, and the updater decided whether a package could
  be read a piece at a time by looking for `.zip` in the URL. It now tries, and falls back to the whole
  download when that does not work. An update over the mirror costs what changed, as it does on GitHub.

## v0.1.1

- The updater names itself to GitHub on every request. Without that header GitHub's API answers 403,
  which stopped an update from being found at all.
- Checked end to end against the published releases: updating reads only the files that changed out of
  the newest release's package over HTTP range requests.

## v0.1.0

- The .NET / Avalonia rewrite of the Python app: hold a key, speak, and LiveAI sends your words with a
  screenshot to ChatGPT or Gemini in a browser window and shows the reply in an overlay.
- Speech recognized on this PC with downloadable sherpa-onnx models, or by the chat site's own dictation.
- Updates in place from GitHub or Mirror酱, reading only the files that changed out of the release's
  package with HTTP range requests, so any installed version updates from the newest release alone.
