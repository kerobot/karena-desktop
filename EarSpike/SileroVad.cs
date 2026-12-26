using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

public sealed class SileroVad : IDisposable
{
    private const int FrameSize = 512;
    private const int ContextSize = 64;
    private readonly int paddingSamples;
    private readonly int silenceFrames;
    private readonly InferenceSession session;
    private float[] state = new float[2 * 1 * 128];
    private readonly float[] context = new float[ContextSize];

    public SileroVad(string modelPath, int silenceMs = 512, int paddingMs = 100)
    {
        if (silenceMs is < 1 or > 60000) throw new ArgumentOutOfRangeException(nameof(silenceMs));
        if (paddingMs is < 1 or > 60000) throw new ArgumentOutOfRangeException(nameof(paddingMs));
        paddingSamples = paddingMs * 16;
        silenceFrames = Math.Max(1, (silenceMs + 31) / 32);
        session = new InferenceSession(modelPath);
    }

    public List<(int Start, int End)> FindSegments(float[] samples)
    {
        var segments = new List<(int Start, int End)>();
        Reset();
        int? start = null;
        int silence = 0;
        for (int offset = 0; offset < samples.Length; offset += FrameSize)
        {
            var frame = new float[FrameSize];
            Array.Copy(samples, offset, frame, 0, Math.Min(FrameSize, samples.Length - offset));
            var probability = ProcessFrame(frame);
            if (probability >= 0.5f)
            {
                start ??= Math.Max(0, offset - paddingSamples);
                silence = 0;
            }
            else if (start.HasValue && ++silence >= silenceFrames)
            {
                var end = Math.Min(samples.Length, offset - (silenceFrames - 1) * FrameSize + paddingSamples);
                segments.Add((start.Value, end));
                start = null;
                silence = 0;
            }
        }
        if (start.HasValue) segments.Add((start.Value, samples.Length));
        return segments;
    }

    public int SilenceFrames => silenceFrames;

    public int PaddingFrames => Math.Max(1, (paddingSamples + FrameSize - 1) / FrameSize);

    public float ProcessFrame(ReadOnlySpan<float> frame)
    {
        if (frame.Length != FrameSize)
            throw new ArgumentException($"A Silero frame must contain exactly {FrameSize} samples.", nameof(frame));

        var input = new float[ContextSize + FrameSize];
        Array.Copy(context, input, ContextSize);
        frame.CopyTo(input.AsSpan(ContextSize));
        Array.Copy(input, FrameSize, context, 0, ContextSize);
        var inputs = new[]
        {
            NamedOnnxValue.CreateFromTensor("input", new DenseTensor<float>(input, [1, ContextSize + FrameSize])),
            NamedOnnxValue.CreateFromTensor("state", new DenseTensor<float>(state, [2, 1, 128])),
            NamedOnnxValue.CreateFromTensor("sr", new DenseTensor<long>(new long[] { 16000 }, Array.Empty<int>()))
        };
        using var output = session.Run(inputs);
        var probability = output.First(x => x.Name == "output").AsTensor<float>().First();
        state = output.First(x => x.Name == "stateN").AsTensor<float>().ToArray();
        return probability;
    }

    public void Reset()
    {
        state = new float[2 * 1 * 128];
        Array.Clear(context);
    }

    public void Dispose() => session.Dispose();
}
