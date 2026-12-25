using EyeSpike.Core;
using Microsoft.AspNetCore.Builder;
using System.Windows;

namespace EyeSpike;

public partial class App : Application
{
    private WebApplication? server;
    private readonly CameraController camera = new(
        new WindowsCameraCapture(System.Windows.Threading.Dispatcher.CurrentDispatcher));

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            var token = Environment.GetEnvironmentVariable("EYE_SPIKE_TOKEN");
            if (string.IsNullOrWhiteSpace(token))
                throw new InvalidOperationException("環境変数 EYE_SPIKE_TOKEN を設定してください。");
            var window = new MainWindow(camera);
            MainWindow = window;
            window.Show();
            server = CaptureApi.Create(camera, token);
            await server.StartAsync();
        }
        catch (Exception)
        {
            MessageBox.Show("起動できません。EYE_SPIKE_TOKEN、ポート 9877、ホットキーの競合を確認してください。",
                "EyeSpike");
            try
            {
                await camera.SetEnabledAsync(false);
                await StopServerAsync();
            }
            finally { Shutdown(1); }
        }
    }

    public async Task StopServerAsync()
    {
        if (server is not null)
        {
            var stopping = server;
            server = null;
            try { await stopping.StopAsync(); }
            finally { await stopping.DisposeAsync(); }
        }
    }
}

