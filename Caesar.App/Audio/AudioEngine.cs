using NAudio.Wave;

namespace Caesar.App.Audio;

/// <summary>
/// Full-duplex Windows audio engine:
/// - Captures 16 kHz 16-bit mono PCM microphone audio in 100ms chunks for Gemini Live API.
/// - Plays back 24 kHz 16-bit mono PCM model speech with instant flush on barge-in interruption.
/// </summary>
public sealed class AudioEngine : IDisposable
{
    public const int InputSampleRate = 16000;
    public const int OutputSampleRate = 24000;

    private WaveInEvent? _waveIn;
    private WaveOutEvent? _waveOut;
    private BufferedWaveProvider? _playbackBuffer;
    private readonly object _lock = new();
    private volatile bool _isMicMuted;
    private volatile bool _muteWhileAiSpeaks;
    private volatile bool _isRunning;
    private bool _seenNonZeroOutputInTurn;
    private DateTime _aiEchoGuardUntilUtc = DateTime.MinValue;

    public event Action<byte[]>? MicrophonePcmCaptured;
    public event Action<float>? MicrophoneLevelChanged;

    public bool IsMicMuted
    {
        get => _isMicMuted;
        set => _isMicMuted = value;
    }

    public bool MuteWhileAiSpeaks
    {
        get => _muteWhileAiSpeaks;
        set => _muteWhileAiSpeaks = value;
    }

    public bool IsAiCurrentlySpeaking
    {
        get
        {
            lock (_lock)
            {
                bool hasBuffered = _playbackBuffer is not null && _playbackBuffer.BufferedBytes > 800;
                return hasBuffered || DateTime.UtcNow < _aiEchoGuardUntilUtc;
            }
        }
    }

    public bool IsRunning => _isRunning;

    public void Start()
    {
        lock (_lock)
        {
            if (_isRunning) return;

            var outFormat = new WaveFormat(OutputSampleRate, 16, 1);
            _playbackBuffer = new BufferedWaveProvider(outFormat)
            {
                BufferDuration = TimeSpan.FromSeconds(15),
                DiscardOnBufferOverflow = true
            };

            _waveOut = new WaveOutEvent { DesiredLatency = 80 };
            _waveOut.Init(_playbackBuffer);
            _waveOut.Play();

            if (WaveInEvent.DeviceCount > 0)
            {
                _waveIn = new WaveInEvent
                {
                    WaveFormat = new WaveFormat(InputSampleRate, 16, 1),
                    BufferMilliseconds = 100
                };
                _waveIn.DataAvailable += OnMicDataAvailable;
                _waveIn.StartRecording();
            }

            _isRunning = true;
            _seenNonZeroOutputInTurn = false;
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            if (!_isRunning) return;
            _isRunning = false;

            if (_waveIn is not null)
            {
                _waveIn.DataAvailable -= OnMicDataAvailable;
                try { _waveIn.StopRecording(); } catch { }
                _waveIn.Dispose();
                _waveIn = null;
            }

            if (_waveOut is not null)
            {
                try { _waveOut.Stop(); } catch { }
                _waveOut.Dispose();
                _waveOut = null;
            }

            _playbackBuffer = null;
            MicrophoneLevelChanged?.Invoke(0f);
        }
    }

    public void EnqueueOutputPcm24k(byte[] pcmBytes)
    {
        if (pcmBytes.Length == 0) return;

        // Per Gemini Live API best practices, discard tiny leading <=4 byte all-zero PCM chunks.
        if (!_seenNonZeroOutputInTurn && pcmBytes.Length <= 4 && pcmBytes.All(b => b == 0))
            return;

        _seenNonZeroOutputInTurn = true;
        lock (_lock)
        {
            _playbackBuffer?.AddSamples(pcmBytes, 0, pcmBytes.Length);
            // Keep a short 220ms post-speech tail guard so speaker room reverb doesn't self-interrupt Caesar.
            double bufferedMs = _playbackBuffer is not null
                ? (_playbackBuffer.BufferedBytes / (OutputSampleRate * 2.0)) * 1000.0
                : 0;
            _aiEchoGuardUntilUtc = DateTime.UtcNow.AddMilliseconds(Math.Min(1200, bufferedMs) + 220);
        }
    }

    public void FlushPlayback()
    {
        lock (_lock)
        {
            _playbackBuffer?.ClearBuffer();
            _seenNonZeroOutputInTurn = false;
            _aiEchoGuardUntilUtc = DateTime.MinValue;
        }
    }

    public void ResetTurnAudioState()
    {
        _seenNonZeroOutputInTurn = false;
    }

    private void OnMicDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (!_isRunning || e.BytesRecorded <= 0) return;

        if (_isMicMuted || (_muteWhileAiSpeaks && IsAiCurrentlySpeaking))
        {
            MicrophoneLevelChanged?.Invoke(0f);
            return;
        }

        // Compute normalized RMS level for UI mic meter.
        double sumSquares = 0;
        int samples = e.BytesRecorded / 2;
        for (int i = 0; i < e.BytesRecorded - 1; i += 2)
        {
            short sample = BitConverter.ToInt16(e.Buffer, i);
            double norm = sample / 32768.0;
            sumSquares += norm * norm;
        }
        float rms = samples > 0 ? (float)Math.Min(1.0, Math.Sqrt(sumSquares / samples) * 3.5) : 0f;
        MicrophoneLevelChanged?.Invoke(rms);

        var chunk = new byte[e.BytesRecorded];
        Buffer.BlockCopy(e.Buffer, 0, chunk, 0, e.BytesRecorded);
        MicrophonePcmCaptured?.Invoke(chunk);
    }

    public void Dispose() => Stop();
}
