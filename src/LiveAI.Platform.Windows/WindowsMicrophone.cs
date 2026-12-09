using LiveAI.Core.Platform;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace LiveAI.Platform.Windows;

/// <summary>
/// Records over WASAPI shared mode in the device's own format and converts to 16 kHz mono at
/// the end. (Virtual cables driven at 48 kHz can deliver silence to a stream opened at 16 kHz.)
/// </summary>
public sealed class WindowsMicrophone : IMicrophone
{
    public IReadOnlyList<string> InputDevices()
    {
        using var enumerator = new MMDeviceEnumerator();
        return enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
            .Select(device => device.FriendlyName).Where(name => name.Length > 0).Distinct().ToList();
    }

    public IMicrophoneRecording Start(string deviceName)
    {
        using var enumerator = new MMDeviceEnumerator();
        var device = deviceName.Length > 0
            ? enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).FirstOrDefault(d => d.FriendlyName == deviceName)
            : null;
        device ??= enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
        return new Recording(device);
    }

    private sealed class Recording : IMicrophoneRecording
    {
        private readonly WasapiCapture _capture;
        private readonly List<float> _mono = new(16_000 * 30);
        private readonly object _lock = new();
        private readonly int _channels;
        private readonly int _rate;
        private readonly Func<byte[], int, float> _sample;
        private readonly int _bytesPerSample;
        private readonly ManualResetEventSlim _stopped = new(false);
        private float _peak;

        public Recording(MMDevice device)
        {
            DeviceName = device.FriendlyName;
            _capture = new WasapiCapture(device, useEventSync: true, audioBufferMillisecondsLength: 50);
            var format = _capture.WaveFormat;
            _channels = Math.Max(1, format.Channels);
            _rate = format.SampleRate;
            _bytesPerSample = format.BitsPerSample / 8;
            var isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat
                          || (format is WaveFormatExtensible extensible
                              && extensible.SubFormat == NAudio.Dmo.AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT);
            _sample = (isFloat, format.BitsPerSample) switch
            {
                (true, 32) => (buffer, offset) => BitConverter.ToSingle(buffer, offset),
                (false, 16) => (buffer, offset) => BitConverter.ToInt16(buffer, offset) / 32768f,
                (false, 24) => (buffer, offset) => ((buffer[offset] << 8 | buffer[offset + 1] << 16 | buffer[offset + 2] << 24) >> 8) / 8388608f,
                (false, 32) => (buffer, offset) => BitConverter.ToInt32(buffer, offset) / 2147483648f,
                _ => throw new NotSupportedException($"Unsupported microphone format: {format}"),
            };
            _capture.DataAvailable += OnData;
            _capture.RecordingStopped += (_, _) => _stopped.Set();
            _capture.StartRecording();
        }

        public string DeviceName { get; }
        public float Peak => _peak;

        private void OnData(object? sender, WaveInEventArgs e)
        {
            var frame = _bytesPerSample * _channels;
            lock (_lock)
            {
                for (var offset = 0; offset + frame <= e.BytesRecorded; offset += frame)
                {
                    // Average the channels into one.
                    float sum = 0;
                    for (var channel = 0; channel < _channels; channel++) sum += _sample(e.Buffer, offset + channel * _bytesPerSample);
                    var value = sum / _channels;
                    var magnitude = Math.Abs(value);
                    if (magnitude > _peak) _peak = magnitude;
                    _mono.Add(value);
                }
            }
        }

        public float[] Stop()
        {
            if (_capture.CaptureState != CaptureState.Stopped)
            {
                _capture.StopRecording();
                _stopped.Wait(TimeSpan.FromSeconds(2));
            }
            float[] source;
            lock (_lock) source = _mono.ToArray();
            return Resample(source, _rate, 16_000);
        }

        /// <summary>Linear interpolation, as the Python app did; plenty for speech recognition.</summary>
        internal static float[] Resample(float[] source, int from, int to)
        {
            if (from == to || source.Length == 0) return source;
            var length = Math.Max(1, (int)Math.Round(source.Length * (double)to / from));
            var result = new float[length];
            var step = (source.Length - 1) / (double)Math.Max(1, length - 1);
            for (var i = 0; i < length; i++)
            {
                var position = i * step;
                var index = (int)position;
                var next = Math.Min(index + 1, source.Length - 1);
                var fraction = (float)(position - index);
                result[i] = source[index] + (source[next] - source[index]) * fraction;
            }
            return result;
        }

        public void Dispose()
        {
            _capture.DataAvailable -= OnData;
            _capture.Dispose();
            _stopped.Dispose();
        }
    }
}
