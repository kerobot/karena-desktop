using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using EyeSpike.Core;

namespace EyeSpike;

public partial class MainWindow : Window
{
    private readonly CameraController camera;
    private HwndSource? source;
    private bool changing;
    private bool closing;
    private bool hotkeyAvailable;

    public MainWindow(CameraController camera)
    {
        this.camera = camera;
        InitializeComponent();
        camera.StateChanged += UpdateStatus;
        Closing += OnClosing;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        source.AddHook(WindowMessage);
        hotkeyAvailable = HotkeyRegistration.TryRegister(
            () => RegisterHotKey(source.Handle, 1, 0x0002 | 0x0004 | 0x4000, 0x77));
        HotkeyStatus.Text = HotkeyRegistration.GetStatusMessage(hotkeyAvailable);
        HotkeyStatus.Foreground = hotkeyAvailable ? Brushes.DarkGreen : Brushes.DarkOrange;
    }

    private IntPtr WindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == 0x0312 && wParam == 1)
        {
            handled = true;
            Toggle_Click(this, new RoutedEventArgs());
        }
        return IntPtr.Zero;
    }

    private async void Toggle_Click(object sender, RoutedEventArgs e)
    {
        if (changing || closing) return;
        changing = true;
        Toggle.IsEnabled = false;
        try { await camera.SetEnabledAsync(!camera.IsEnabled); }
        finally
        {
            changing = false;
            if (!closing) Toggle.IsEnabled = true;
        }
    }

    private void UpdateStatus()
    {
        if (Dispatcher.HasShutdownStarted) return;
        // A synchronous UI update makes the indicator visible before opening the camera.
        Dispatcher.Invoke(() =>
        {
            if (camera.IsCapturing && WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;
            Status.Text = camera.IsCapturing ? "● カメラ使用中" :
                camera.IsEnabled ? "カメラ ON（要求待ち）" : "カメラ OFF";
            Status.Foreground = camera.IsCapturing ? Brushes.Red :
                camera.IsEnabled ? Brushes.DarkGreen : Brushes.Gray;
            Toggle.Content = camera.IsEnabled ? "カメラを OFF にする" : "カメラを ON にする";
        });
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (closing) return;
        e.Cancel = true;
        closing = true;
        Toggle.IsEnabled = false;
        try
        {
            await camera.SetEnabledAsync(false);
            await ((App)Application.Current).StopServerAsync();
        }
        catch (Exception)
        {
            MessageBox.Show("終了処理でエラーが発生しました。カメラの使用表示を確認してください。",
                "EyeSpike");
        }
        finally
        {
            camera.StateChanged -= UpdateStatus;
            if (source is not null)
            {
                UnregisterHotKey(source.Handle, 1);
                source.RemoveHook(WindowMessage);
            }
            Close();
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
}