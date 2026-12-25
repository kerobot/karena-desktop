namespace EyeSpike.Core;

public sealed record CameraFrame(byte[] Jpeg, uint Width, uint Height);

public interface ICameraCapture
{
    Task<CameraFrame> CaptureAsync(CancellationToken cancellationToken);
}
