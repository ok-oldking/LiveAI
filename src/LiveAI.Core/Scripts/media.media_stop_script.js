() => {
    // Read aloud can use an Audio object outside the DOM.
    const mediaElements = new Set([
        window.__liveGptReadAloudTracker?.media,
        ...document.querySelectorAll('audio, video')
    ]);
    for (const media of mediaElements) {
        if (!media) continue;
        media.pause();
        try { media.currentTime = 0; } catch (_) {}
    }
}
