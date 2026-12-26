namespace IntegrationConsole;

public sealed class StreamingSpeechSegmenter
{
    private readonly Queue<float[]> _preRoll = new();
    private List<float[]>? _speech;
    private int _silence;
    private int _speechSamples;

    public StreamingSpeechSegmenter(
        int silenceFrames, int paddingFrames, int maximumSpeechFrames = 1875, float speechThreshold = 0.5f)
    {
        if (silenceFrames < 1)
            throw new ArgumentOutOfRangeException(nameof(silenceFrames));
        if (paddingFrames < 0)
            throw new ArgumentOutOfRangeException(nameof(paddingFrames));
        if (maximumSpeechFrames < 1)
            throw new ArgumentOutOfRangeException(nameof(maximumSpeechFrames));
        if (!float.IsFinite(speechThreshold) || speechThreshold is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(speechThreshold));
        SilenceFrames = silenceFrames;
        PaddingFrames = paddingFrames;
        MaximumSpeechFrames = maximumSpeechFrames;
        SpeechThreshold = speechThreshold;
    }

    public int SilenceFrames { get; }
    public int PaddingFrames { get; }
    public int MaximumSpeechFrames { get; }
    public float SpeechThreshold { get; }
    public bool IsInSpeech => _speech is not null;
    public string? LastEndReason { get; private set; }
    public int LastSpeechSamples { get; private set; }

    public float[]? AddFrame(ReadOnlySpan<float> frame, float probability)
    {
        LastEndReason = null;
        if (frame.IsEmpty)
            throw new ArgumentException("Audio frame cannot be empty.", nameof(frame));

        if (probability >= SpeechThreshold)
        {
            if (_speech is null)
                _speech = _preRoll.ToList();
            _speech.Add(frame.ToArray());
            _speechSamples += frame.Length;
            _silence = 0;
            _preRoll.Clear();
            if (_speech.Count >= MaximumSpeechFrames)
            {
                LastEndReason = "maximum duration";
                return FinishSegment(trimSilence: false);
            }
            return null;
        }

        if (_speech is null)
        {
            AddPreRoll(frame);
            return null;
        }

        _speech.Add(frame.ToArray());
        if (++_silence < SilenceFrames)
            return null;

        LastEndReason = "silence timeout";
        return FinishSegment(trimSilence: true);
    }

    private float[] FinishSegment(bool trimSilence)
    {
        if (_speech is null)
            throw new InvalidOperationException("No speech segment is active.");

        var excessSilence = Math.Max(0, _silence - PaddingFrames);
        if (trimSilence && excessSilence > 0)
            _speech.RemoveRange(_speech.Count - _silence, excessSilence);
        var result = _speech.SelectMany(samples => samples).ToArray();
        LastSpeechSamples = _speechSamples;
        _speech = null;
        _silence = 0;
        _speechSamples = 0;
        _preRoll.Clear();
        return result;
    }

    public void Reset()
    {
        _speech = null;
        _silence = 0;
        _speechSamples = 0;
        LastSpeechSamples = 0;
        _preRoll.Clear();
        LastEndReason = null;
    }

    private void AddPreRoll(ReadOnlySpan<float> frame)
    {
        if (PaddingFrames == 0)
            return;
        _preRoll.Enqueue(frame.ToArray());
        while (_preRoll.Count > PaddingFrames)
            _preRoll.Dequeue();
    }
}
