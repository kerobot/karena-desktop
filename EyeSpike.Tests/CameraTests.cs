using EyeSpike.Core;
using Microsoft.AspNetCore.Http;
using System.ComponentModel;
using System.Net.Sockets;

namespace EyeSpike.Tests;

public class CameraTests
{
    private const string Token = "unit-test-only";

    [Fact]
    public void FailedHotkeyRegistrationKeepsButtonOnlyFallbackAvailable()
    {
        var attempts = 0;
        var available = HotkeyRegistration.TryRegister(() =>
        {
            attempts++;
            return false;
        });
        Assert.False(available);
        Assert.Equal(1, attempts);
        Assert.Equal("ホットキー利用不可（画面ボタンのみ）",
            HotkeyRegistration.GetStatusMessage(available));
    }

    [Fact]
    public void HotkeyRegistrationWin32FailureUsesButtonOnlyFallback()
    {
        Assert.False(HotkeyRegistration.TryRegister(
            () => throw new Win32Exception(5)));
    }

    [Fact]
    public void StartupErrorsDistinguishPortConflictWithoutExposingExceptionDetails()
    {
        var message = StartupErrors.GetMessage(new IOException(
            "private host details", new SocketException((int)SocketError.AddressAlreadyInUse)));
        Assert.Equal("起動できません。API ポート 9877 は使用中です。", message);
        Assert.DoesNotContain("private host details", message);
    }

    [Fact]
    public void StartupErrorsDoNotTreatOtherFailuresAsPortConflicts()
    {
        var message = StartupErrors.GetMessage(new IOException("private device details"));
        Assert.Equal("起動できません。サービスの設定と API ポート 9877 を確認してください。", message);
        Assert.DoesNotContain("private device details", message);
    }

    [Fact]
    public void MissingTokenMessageDoesNotContainASecret()
    {
        Assert.Equal("起動できません。環境変数 EYE_SPIKE_TOKEN が未設定です。",
            StartupErrors.TokenNotConfigured);
        Assert.DoesNotContain(Token, StartupErrors.TokenNotConfigured);
    }

    [Fact]
    public async Task OffNeverTouchesCameraEvenAfterEnableAndDisable()
    {
        var fake = new FakeCamera();
        var camera = new CameraController(fake);
        await Assert.ThrowsAsync<CameraOffException>(() => camera.CaptureAsync(default));
        await camera.SetEnabledAsync(true);
        Assert.Equal(0, fake.Calls);
        await camera.SetEnabledAsync(false);
        await Assert.ThrowsAsync<CameraOffException>(() => camera.CaptureAsync(default));
        Assert.Equal(0, fake.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("invalid")]
    [InlineData("Basic unit-test-only")]
    [InlineData("invalid invalid")]
    [InlineData("Bearer")]
    public async Task UnauthorizedNeverTouchesCamera(string authorization)
    {
        var fake = new FakeCamera();
        var camera = new CameraController(fake);
        await camera.SetEnabledAsync(true);
        var context = Context(authorization);
        await CaptureApi.HandleAsync(context, camera, Token);
        Assert.Equal(401, context.Response.StatusCode);
        Assert.Equal(0, fake.Calls);
        Assert.Equal(0, context.Response.Body.Length);
    }

    [Fact]
    public async Task WrongBearerTokenIsRejected()
    {
        var fake = new FakeCamera();
        var camera = new CameraController(fake);
        await camera.SetEnabledAsync(true);
        var context = Context(string.Concat("Bearer ", "incorrect-test-value"));
        await CaptureApi.HandleAsync(context, camera, Token);
        Assert.Equal(401, context.Response.StatusCode);
        Assert.Equal(0, fake.Calls);
    }

    [Fact]
    public async Task AuthorizedOffReturnsConflict()
    {
        var fake = new FakeCamera();
        var context = Context(string.Concat("Bearer ", Token));
        await CaptureApi.HandleAsync(context, new CameraController(fake), Token);
        Assert.Equal(409, context.Response.StatusCode);
        Assert.Equal(0, fake.Calls);
    }

    [Fact]
    public async Task AuthorizedCaptureReturnsImageMetricsAndActiveIndicator()
    {
        var fake = new FakeCamera();
        var camera = new CameraController(fake);
        var observedActive = false;
        fake.Capture = _ =>
        {
            observedActive = camera.IsCapturing;
            return Task.FromResult(new CameraFrame([1, 2, 3], 640, 480));
        };
        var states = new List<bool>();
        camera.StateChanged += () => states.Add(camera.IsCapturing);
        await camera.SetEnabledAsync(true);
        var context = Context(string.Concat("Bearer ", Token));
        await CaptureApi.HandleAsync(context, camera, Token);
        Assert.Equal(200, context.Response.StatusCode);
        Assert.Equal("image/jpeg", context.Response.ContentType);
        Assert.Equal(new byte[] { 1, 2, 3 }, ((MemoryStream)context.Response.Body).ToArray());
        Assert.Equal("640", context.Response.Headers["X-Image-Width"]);
        Assert.Equal("480", context.Response.Headers["X-Image-Height"]);
        Assert.NotEmpty(context.Response.Headers["X-Capture-Ms"].ToString());
        Assert.NotEmpty(context.Response.Headers["X-Process-Cpu-Percent"].ToString());
        Assert.Equal("no-store", context.Response.Headers.CacheControl);
        Assert.True(observedActive);
        Assert.Contains(true, states);
        Assert.False(camera.IsCapturing);
        Assert.Equal(1, fake.Calls);
    }

    [Fact]
    public async Task OffCancelsInFlightAndWaitsForRelease()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = false;
        var fake = new FakeCamera
        {
            Capture = async token =>
            {
                started.SetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, token);
                    throw new InvalidOperationException();
                }
                finally { released = true; }
            }
        };
        var camera = new CameraController(fake);
        await camera.SetEnabledAsync(true);
        var capture = camera.CaptureAsync(default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await camera.SetEnabledAsync(false);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => capture);
        Assert.True(released);
        Assert.False(camera.IsCapturing);
        Assert.False(camera.IsEnabled);
        await Assert.ThrowsAsync<CameraOffException>(() => camera.CaptureAsync(default));
        Assert.Equal(1, fake.Calls);
    }

    [Fact]
    public async Task ConcurrentRequestDoesNotQueueAnotherCapture()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeCamera
        {
            Capture = async token =>
            {
                started.SetResult();
                await Task.Delay(Timeout.Infinite, token);
                return new CameraFrame([], 0, 0);
            }
        };
        var camera = new CameraController(fake);
        await camera.SetEnabledAsync(true);
        var first = camera.CaptureAsync(default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var context = Context(string.Concat("Bearer ", Token));
        await CaptureApi.HandleAsync(context, camera, Token);
        Assert.Equal(503, context.Response.StatusCode);
        await camera.SetEnabledAsync(false);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.Equal(1, fake.Calls);
    }

    [Fact]
    public async Task CameraFailureResetsIndicatorAndDoesNotLeakError()
    {
        var fake = new FakeCamera
        {
            Capture = _ => throw new IOException("private device details")
        };
        var camera = new CameraController(fake);
        await camera.SetEnabledAsync(true);
        var context = Context(string.Concat("Bearer ", Token));
        await CaptureApi.HandleAsync(context, camera, Token);
        Assert.Equal(503, context.Response.StatusCode);
        Assert.False(camera.IsCapturing);
        Assert.Equal(0, context.Response.Body.Length);
    }

    [Fact]
    public async Task DisconnectedRequestDoesNotTouchCamera()
    {
        var fake = new FakeCamera();
        var camera = new CameraController(fake);
        await camera.SetEnabledAsync(true);
        var context = Context(string.Concat("Bearer ", Token));
        context.RequestAborted = new CancellationToken(true);
        await CaptureApi.HandleAsync(context, camera, Token);
        Assert.Equal(503, context.Response.StatusCode);
        Assert.Equal(0, fake.Calls);
    }

    [Fact]
    public async Task FailedStatusObserverStillReleasesCaptureLock()
    {
        var fake = new FakeCamera();
        var camera = new CameraController(fake);
        await camera.SetEnabledAsync(true);
        Action observer = () => throw new InvalidOperationException("UI unavailable");
        camera.StateChanged += observer;
        await Assert.ThrowsAsync<InvalidOperationException>(() => camera.CaptureAsync(default));
        camera.StateChanged -= observer;
        Assert.False(camera.IsCapturing);
        await camera.SetEnabledAsync(false).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(camera.IsEnabled);
        Assert.Equal(0, fake.Calls);
    }

    [Fact]
    public async Task CancellationBeforeDeviceCallNeverTouchesCamera()
    {
        var fake = new FakeCamera();
        var camera = new CameraController(fake);
        Task? disable = null;
        camera.StateChanged += () =>
        {
            if (camera.IsCapturing && camera.IsEnabled)
                disable = camera.SetEnabledAsync(false);
        };
        await camera.SetEnabledAsync(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => camera.CaptureAsync(default));
        Assert.NotNull(disable);
        await disable.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(camera.IsEnabled);
        Assert.Equal(0, fake.Calls);
    }

    private static DefaultHttpContext Context(string authorization)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = authorization;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private sealed class FakeCamera : ICameraCapture
    {
        public int Calls { get; private set; }
        public Func<CancellationToken, Task<CameraFrame>> Capture { get; set; } =
            _ => Task.FromResult(new CameraFrame([1, 2, 3], 640, 480));

        public Task<CameraFrame> CaptureAsync(CancellationToken cancellationToken)
        {
            Calls++;
            return Capture(cancellationToken);
        }
    }
}
