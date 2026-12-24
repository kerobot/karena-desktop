using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

internal sealed class SileroVad : IDisposable
{
    private const int FrameSize = 512;
    private const int ContextSize = 64;
    private const int Padding = 1600;
    private const int SilenceFrames = 16;
    private readonly InferenceSession session;

    public SileroVad(string modelPath) => session = new InferenceSession(modelPath);

    public List<(int Start, int End)> FindSegments(float[] samples)
    {
        var segments = new List<(int Start, int End)>();
        var state = new float[2 * 1 * 128];
        var context = new float[ContextSize];
        int? start = null;
        int silence = 0;
        for (int offset = 0; offset < samples.Length; offset += FrameSize)
        {
            var input = new float[ContextSize + FrameSize];
            Array.Copy(context, input, ContextSize);
            Array.Copy(samples, offset, input, ContextSize, Math.Min(FrameSize, samples.Length - offset));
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
            if (probability >= 0.5f)
            {
                start ??= Math.Max(0, offset - Padding);
                silence = 0;
            }
            else if (start.HasValue && ++silence >= SilenceFrames)
            {
                var end = Math.Min(samples.Length, offset - (SilenceFrames - 1) * FrameSize + Padding);
                segments.Add((start.Value, end));
                start = null;
                silence = 0;
            }
        }
        if (start.HasValue) segments.Add((start.Value, samples.Length));
        return segments;
    }

    public void Dispose() => session.Dispose();
}
