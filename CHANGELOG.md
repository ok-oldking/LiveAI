# Changelog

The in-app updater shows the sections below for every version newer than the one installed, so each
release needs a `## vX.Y.Z` heading here before it is tagged.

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
