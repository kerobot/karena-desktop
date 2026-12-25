using System.Diagnostics;

namespace EyeSpike.Core;

public sealed record CaptureResult(CameraFrame Frame, double ElapsedMilliseconds, double CpuPercent);
public sealed class CameraOffException : Exception;

public sealed class CameraController(ICameraCapture camera)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly object sync = new();
    private bool enabled;
    private bool capturing;
    private CancellationTokenSource? currentCapture;

    public event Action? StateChanged;

    public bool IsEnabled { get { lock (sync) return enabled; } }
    public bool IsCapturing { get { lock (sync) return capturing; } }

    public async Task SetEnabledAsync(bool value)
    {
        if (!value)
        {
            lock (sync)
            {
                enabled = false;
                currentCapture?.Cancel();
            }
            StateChanged?.Invoke();
        }

        await gate.WaitAsync();
        try
        {
            lock (sync) enabled = value;
            StateChanged?.Invoke();
        }
        finally { gate.Release(); }
    }

    public async Task<CaptureResult> CaptureAsync(CancellationToken cancellationToken)
    {
        // Reject rather than queue requests that could capture after a later ON.
        lock (sync)
            if (!enabled) throw new CameraOffException();
        if (!await gate.WaitAsync(0, cancellationToken))
            throw new InvalidOperationException("Camera is busy.");

        try
        {
            CancellationToken token;
            lock (sync)
            {
                if (!enabled) throw new CameraOffException();
                currentCapture = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                currentCapture.CancelAfter(TimeSpan.FromSeconds(10));
                token = currentCapture.Token;
                capturing = true;
            }
            StateChanged?.Invoke();
            using var process = Process.GetCurrentProcess();
            var cpuStart = process.TotalProcessorTime;
            var watch = Stopwatch.StartNew();
            token.ThrowIfCancellationRequested();
            var frame = await camera.CaptureAsync(token);
            token.ThrowIfCancellationRequested();
            watch.Stop();
            var cpu = (process.TotalProcessorTime - cpuStart).TotalMilliseconds /
                Math.Max(watch.Elapsed.TotalMilliseconds, 0.001) / Environment.ProcessorCount * 100;
            return new CaptureResult(frame, watch.Elapsed.TotalMilliseconds, cpu);
        }
        finally
        {
            lock (sync)
            {
                capturing = false;
                currentCapture?.Dispose();
                currentCapture = null;
            }
            try { StateChanged?.Invoke(); }
            finally { gate.Release(); }
        }
    }
}
