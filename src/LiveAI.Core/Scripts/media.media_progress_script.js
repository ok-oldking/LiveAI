() => {
    const tracker = window.__liveGptReadAloudTracker;
    const media = tracker?.media ||
        [...document.querySelectorAll('audio, video')].find(item =>
            !item.paused || item.currentTime > 0
        );
    if (!media) return null;
    window.__liveGptSampleMedia?.();
    const source = window.__liveGptMediaSources?.get(media.currentSrc || media.src)?.deref();
    return {
        playCount: tracker?.playCount || 0,
        mediaCount: tracker?.mediaCount || 0,
        playedTime: tracker?.playedTime || 0,
        // A growing MediaSource duration describes the buffered prefix only.
        durationIsFinal: !source || source.readyState === 'ended',
        currentTime: Number.isFinite(media.currentTime)
            ? media.currentTime : 0,
        duration: Number.isFinite(media.duration)
            ? media.duration : null,
        paused: media.paused,
        ended: media.ended
    };
}
