using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace EyeSpike.Core;

public static class CaptureApi
{
    public static WebApplication Create(CameraController camera, string token)
    {
        if (string.IsNullOrWhiteSpace(token))
            throw new ArgumentException("EYE_SPIKE_TOKEN must be set.", nameof(token));

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 9877);
            options.Limits.MaxRequestBodySize = 0;
            options.Limits.MaxConcurrentConnections = 8;
        });
        var app = builder.Build();
        app.MapPost("/capture", (HttpContext context) => HandleAsync(context, camera, token));
        return app;
    }

    public static async Task HandleAsync(HttpContext context, CameraController camera, string token)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        var supplied = context.Request.Headers.Authorization.ToString();
        if (string.IsNullOrWhiteSpace(token) || !CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(supplied)),
            SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat("Bearer ", token)))))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        CaptureResult result;
        try
        {
            result = await camera.CaptureAsync(context.RequestAborted);
        }
        catch (CameraOffException)
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            return;
        }
        catch (OperationCanceledException)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        catch (Exception)
        {
            // Do not expose device details, exception text or images in logs.
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        context.Response.ContentType = "image/jpeg";
        context.Response.ContentLength = result.Frame.Jpeg.Length;
        context.Response.Headers["X-Image-Width"] = result.Frame.Width.ToString(CultureInfo.InvariantCulture);
        context.Response.Headers["X-Image-Height"] = result.Frame.Height.ToString(CultureInfo.InvariantCulture);
        context.Response.Headers["X-Capture-Ms"] = result.ElapsedMilliseconds.ToString("F2", CultureInfo.InvariantCulture);
        context.Response.Headers["X-Process-Cpu-Percent"] = result.CpuPercent.ToString("F2", CultureInfo.InvariantCulture);
        await context.Response.Body.WriteAsync(result.Frame.Jpeg, context.RequestAborted);
    }
}
