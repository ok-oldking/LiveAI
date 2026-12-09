() => {
    const devices = navigator.mediaDevices;
    if (!devices || typeof devices.getUserMedia !== 'function') return false;
    if (!window.__liveGptDictation) {
        window.__liveGptDictation = {opened: 0, openedAt: 0, error: '', connecting: false};
    }
    const state = window.__liveGptDictation;
    if (!devices.__liveGptHooked) {
        const original = devices.getUserMedia.bind(devices);
        devices.getUserMedia = function (constraints) {
            return original(constraints).then(stream => {
                if (constraints && constraints.audio) {
                    state.opened += 1;
                    state.openedAt = Date.now();
                    state.connecting = true;
                    state.error = '';
                }
                return stream;
            }, error => {
                state.error = (error && error.name) || 'Error';
                throw error;
            });
        };
        devices.__liveGptHooked = true;
    }
    return true;
}
