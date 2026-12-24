using System.Diagnostics;

internal sealed class GpuMemoryMonitor : IDisposable
{
    private readonly CancellationTokenSource cancellation = new();
    private readonly Task worker;
    private long peakBytes;
    private bool observed;
    private string? error;

    public GpuMemoryMonitor()
    {
        worker = Task.Run(async () =>
        {
            if (!OperatingSystem.IsWindows())
            {
                error = "Windows GPU performance counters are unavailable on this OS";
                return;
            }
            try
            {
                var category = new PerformanceCounterCategory("GPU Process Memory");
                while (!cancellation.IsCancellationRequested)
                {
                    var counters = category.ReadCategory()["Dedicated Usage"];
                    long bytes = 0;
                    foreach (System.Collections.DictionaryEntry item in counters)
                    {
                        var instance = (string)item.Key;
                        if (instance.StartsWith($"pid_{Environment.ProcessId}_", StringComparison.OrdinalIgnoreCase))
                        {
                            bytes += ((InstanceData)item.Value!).RawValue;
                            observed = true;
                        }
                    }
                    peakBytes = Math.Max(peakBytes, bytes);
                    await Task.Delay(250, cancellation.Token);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { error = ex.Message; }
        });
    }

    public void Report()
    {
        cancellation.Cancel();
        worker.GetAwaiter().GetResult();
        Console.WriteLine(error != null ? $"VRAM: unavailable ({error})"
            : observed ? $"VRAM: sampled peak process dedicated usage {peakBytes / 1048576.0:F1} MiB (250 ms)"
            : "VRAM: unavailable (no GPU process counter instance observed)");
    }

    public void Dispose()
    {
        cancellation.Cancel();
        worker.GetAwaiter().GetResult();
        cancellation.Dispose();
    }
}
