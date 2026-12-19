# LiveAI integration testing

The user authorizes sending harmless test messages through LiveAI and its chat integrations without asking again. This includes generated test images and follow-up prompts to verify delivery, history and replies. Prefer the existing **LiveAI test reply** chat in the **wow forever** ChatGPT project when testing Codex Desktop. Use synthetic data, avoid private screen content, and leave unrelated conversations untouched.

## Release downloads

Keep MirrorChyan and GitHub release checks and downloads disabled during routine work, including partial downloads and CDK queries. Only contact a service when the user explicitly requests it or a change to the related functionality requires live verification. Prefer offline tests. When needed, use a targeted test filter and scope the opt-in to that command with `dotnet test --environment LIVEAI_LIVE_MIRROR=1` for MirrorChyan or `--environment LIVEAI_LIVE=1` for GitHub. The mirror upgrade test needs both because it downloads the older release from GitHub.
