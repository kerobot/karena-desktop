using EyeSpike.Core;
using System.Windows.Threading;
using Windows.Media.Capture;
using Windows.Media.MediaProperties;
using Windows.Storage.Streams;

namespace EyeSpike;

public sealed class WindowsCameraCapture(Dispatcher dispatcher) : ICameraCapture
{
    public Task<CameraFrame> CaptureAsync(CancellationToken cancellationToken) =>
        dispatcher.InvokeAsync(() => CaptureOnUiAsync(cancellationToken)).Task.Unwrap();

    private static async Task<CameraFrame> CaptureOnUiAsync(CancellationToken cancellationToken)
    {
        // Let WPF render the active indicator before touching the device.
        await Dispatcher.Yield(DispatcherPriority.Background);
        cancellationToken.ThrowIfCancellationRequested();
        using var camera = new MediaCapture();
        await camera.InitializeAsync(new MediaCaptureInitializationSettings
        {
            StreamingCaptureMode = StreamingCaptureMode.Video,
            MemoryPreference = MediaCaptureMemoryPreference.Cpu
        }).AsTask(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        using var stream = new InMemoryRandomAccessStream();
        await camera.CapturePhotoToStreamAsync(ImageEncodingProperties.CreateJpeg(), stream)
            .AsTask(cancellationToken);
        stream.Seek(0);
        var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream)
            .AsTask(cancellationToken);
        stream.Seek(0);
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync(checked((uint)stream.Size)).AsTask(cancellationToken);
        var jpeg = new byte[checked((int)stream.Size)];
        reader.ReadBytes(jpeg);
        return new CameraFrame(jpeg, decoder.PixelWidth, decoder.PixelHeight);
    }
}
