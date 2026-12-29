using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Bridge;

namespace ChatApp;

public partial class MainWindow : Window
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly ObservableCollection<ChatLogEntry> _entries = [];
    private readonly HttpClient _client = new() { Timeout = TimeSpan.FromMinutes(3) };
    private readonly HttpClient _eventClient = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly CancellationTokenSource _shutdown = new();
    private readonly DispatcherTimer _statusTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _blinkTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly string _imageDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "karena-desktop", "images");
    private readonly Uri? _apiBase;
    private readonly string? _token;
    private string _expression = "happy";
    private string? _renderedExpression;

    public MainWindow()
    {
        InitializeComponent();
        ConversationLog.ItemsSource = _entries;
        var address = Environment.GetEnvironmentVariable("KARENA_CHAT_API_URL") ??
            "http://127.0.0.1:9879/";
        if (Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.IsLoopback &&
            uri.Scheme == Uri.UriSchemeHttp)
            _apiBase = uri.AbsoluteUri.EndsWith("/", StringComparison.Ordinal)
                ? uri : new Uri(uri.AbsoluteUri + "/", UriKind.Absolute);
        _token = Environment.GetEnvironmentVariable("EAR_SPIKE_API_TOKEN");

        LoadRoom();
        UpdateCharacter();
        BeginBreathing();
        _statusTimer.Tick += async (_, _) => await RefreshStatusAsync(_shutdown.Token);
        _blinkTimer.Tick += (_, _) => Blink();
        Loaded += OnLoaded;
        Closing += OnClosing;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _statusTimer.Start();
        _blinkTimer.Start();
        await RefreshStatusAsync(_shutdown.Token);
        _ = ReadEventsAsync(_shutdown.Token);
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _shutdown.Cancel();
        _statusTimer.Stop();
        _blinkTimer.Stop();
        _client.Dispose();
        _eventClient.Dispose();
        _shutdown.Dispose();
    }

    private async void SendButton_Click(object sender, RoutedEventArgs e) => await SendMessageAsync();

    private async void MessageInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            e.Handled = true;
            await SendMessageAsync();
        }
    }

    private async Task SendMessageAsync()
    {
        var text = MessageInput.Text.Trim();
        if (string.IsNullOrEmpty(text) || !TryCreateRequest(HttpMethod.Post, "chat", out var request))
            return;

        SendButton.IsEnabled = false;
        StatusText.Text = "送信中";
        try
        {
            request!.Content = JsonContent.Create(new { text }, options: JsonOptions);
            using var response = await _client.SendAsync(request, _shutdown.Token);
            response.EnsureSuccessStatusCode();
            MessageInput.Clear();
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            StatusText.Text = "送信できません。IntegrationConsole の起動を確認してください。";
        }
        finally
        {
            request?.Dispose();
            SendButton.IsEnabled = true;
        }
    }

    private async Task ReadEventsAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (!TryCreateRequest(HttpMethod.Get, "events", out var request))
            {
                await Dispatcher.InvokeAsync(() => StatusText.Text = "EAR_SPIKE_API_TOKEN を設定してください。");
                return;
            }

            try
            {
                using (request)
                using (var response = await _eventClient.SendAsync(request!,
                           HttpCompletionOption.ResponseHeadersRead, cancellationToken))
                {
                    response.EnsureSuccessStatusCode();
                    using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                    using var reader = new StreamReader(stream);
                    while (await reader.ReadLineAsync(cancellationToken) is { } line)
                    {
                        var utterance = JsonSerializer.Deserialize<Utterance>(line, JsonOptions);
                        if (utterance is not null)
                            await Dispatcher.InvokeAsync(() => AddEntry(utterance));
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException)
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    StatusText.Text = "IntegrationConsole に接続中…";
                });
                try { await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task RefreshStatusAsync(CancellationToken cancellationToken)
    {
        if (!TryCreateRequest(HttpMethod.Get, "status", out var request))
        {
            StatusText.Text = _token is null ? "EAR_SPIKE_API_TOKEN を設定してください。" : "接続待ち";
            AudioStatusText.Text = "音声入力 接続待ち";
            return;
        }
        try
        {
            using var requestMessage = request!;
            using var response = await _client.SendAsync(requestMessage, cancellationToken);
            response.EnsureSuccessStatusCode();
            var status = await response.Content.ReadFromJsonAsync<ChatStatus>(JsonOptions, cancellationToken);
            if (status is null)
                return;
            AffinityText.Text = status.Intimacy.ToString();
            var humidityIndex = status.HumidityIndex ?? status.HumidityLevel switch
            {
                "shy" => 1,
                "warm" => 2,
                "maximum" => 3,
                _ => 0
            };
            HumidityHearts.Text = humidityIndex < 4
                ? new string('♥', Math.Max(0, humidityIndex) + 1)
                : $"♥ × {humidityIndex + 1L}";
            StatusText.Text = status.IsSpeaking ? "カレナが話しています" : "接続中";
            AudioStatusText.Text = status.IsSpeaking ? "🔊 カレナが発話中" : "🎙 聞き取り中";
            _expression = status.Expression;
            UpdateCharacter();
            UpdateMouth(status.IsSpeaking);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            StatusText.Text = "IntegrationConsole に接続中…";
            AudioStatusText.Text = "音声入力 接続待ち";
        }
    }

    private bool TryCreateRequest(HttpMethod method, string path, out HttpRequestMessage? request)
    {
        request = null;
        if (_apiBase is null || string.IsNullOrWhiteSpace(_token))
            return false;
        request = new HttpRequestMessage(method, new System.Uri(_apiBase, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        return true;
    }

    private void AddEntry(Utterance utterance)
    {
        var line = ConversationLogFormatter.Format(utterance);
        if (line is null)
            return;

        var background = line.Direction switch
        {
            "ear" => new SolidColorBrush(Color.FromArgb(220, 238, 232, 247)),
            "narration" => new SolidColorBrush(Color.FromArgb(220, 244, 239, 230)),
            _ => new SolidColorBrush(Color.FromArgb(220, 252, 232, 237))
        };
        _entries.Add(new ChatLogEntry(line.Label, line.Text, background));
        while (_entries.Count > 300)
            _entries.RemoveAt(0);
        LogScroll.ScrollToEnd();
        if (line.Direction == "mouth")
            UpdateMouth(true);
    }

    private void LoadRoom()
    {
        var room = LoadImage("room.png");
        if (room is not null)
        {
            RoomImage.Source = room;
            RoomPlaceholder.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateCharacter()
    {
        if (_renderedExpression == _expression)
            return;
        _renderedExpression = _expression;
        var expressionImage = LoadImage(_expression + ".png");
        var character = expressionImage ?? LoadImage("karena.png");
        CharacterImage.Source = character;
        CharacterImage.Visibility = character is null ? Visibility.Collapsed : Visibility.Visible;
        if (CharacterImage.RenderTransform is not ScaleTransform)
        {
            CharacterImage.RenderTransformOrigin = new Point(0.5, 0.5);
            CharacterImage.RenderTransform = new ScaleTransform(1, 1);
        }
        Placeholder.Visibility = character is null ? Visibility.Visible : Visibility.Collapsed;
        AssetHint.Visibility = character is null ? Visibility.Visible : Visibility.Collapsed;

        var blush = _expression is "blushing" or "wateryeyes";
        LeftCheek.Opacity = blush ? 1 : 0.25;
        RightCheek.Opacity = blush ? 1 : 0.25;
        if (_expression == "wateryeyes")
        {
            LeftEye.Fill = Brushes.LightSkyBlue;
            RightEye.Fill = Brushes.LightSkyBlue;
        }
        else
        {
            LeftEye.Fill = new SolidColorBrush(Color.FromRgb(75, 53, 69));
            RightEye.Fill = LeftEye.Fill;
        }
    }

    private BitmapImage? LoadImage(string fileName)
    {
        var path = Path.Combine(_imageDirectory, fileName);
        if (!File.Exists(path))
            return null;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new System.Uri(path, UriKind.Absolute);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception exception) when (exception is IOException or FileFormatException or
            InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    private void BeginBreathing()
    {
        var breathing = new System.Windows.Media.Animation.DoubleAnimation(1.0, 1.018,
            TimeSpan.FromSeconds(2.4))
        {
            AutoReverse = true,
            RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever
        };
        BreathingTransform.BeginAnimation(ScaleTransform.ScaleYProperty, breathing);
    }

    private void UpdateMouth(bool speaking)
    {
        var imageTransform = CharacterImage.RenderTransform as ScaleTransform;
        if (imageTransform is not null)
        {
            var imageAnimation = speaking
                ? new System.Windows.Media.Animation.DoubleAnimation(1.0, 1.008,
                    TimeSpan.FromMilliseconds(130))
                {
                    AutoReverse = true,
                    RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever
                }
                : null;
            imageTransform.BeginAnimation(ScaleTransform.ScaleYProperty, imageAnimation);
            if (!speaking)
                imageTransform.ScaleY = 1;
        }
        var animation = speaking
            ? new System.Windows.Media.Animation.DoubleAnimation(0.35, 1.0, TimeSpan.FromMilliseconds(130))
            {
                AutoReverse = true,
                RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever
            }
            : null;
        MouthTransform.BeginAnimation(ScaleTransform.ScaleYProperty, animation);
        if (!speaking)
            MouthTransform.ScaleY = 0.35;
    }

    private async void Blink()
    {
        if (CharacterImage.Visibility == Visibility.Visible)
        {
            var original = CharacterImage.Source;
            var closedEyes = LoadImage("blink.png");
            if (closedEyes is not null)
                CharacterImage.Source = closedEyes;
            else
                ImageBlinkLine.Visibility = Visibility.Visible;
            await Task.Delay(120);
            if (!IsLoaded)
                return;
            CharacterImage.Source = original;
            ImageBlinkLine.Visibility = Visibility.Collapsed;
            _blinkTimer.Interval = TimeSpan.FromSeconds(Random.Shared.Next(3, 7));
            return;
        }

        LeftEye.Visibility = Visibility.Collapsed;
        RightEye.Visibility = Visibility.Collapsed;
        BlinkLine.Visibility = Visibility.Visible;
        BlinkLineRight.Visibility = Visibility.Visible;
        await Task.Delay(120);
        if (!IsLoaded)
            return;
        LeftEye.Visibility = Visibility.Visible;
        RightEye.Visibility = Visibility.Visible;
        BlinkLine.Visibility = Visibility.Collapsed;
        BlinkLineRight.Visibility = Visibility.Collapsed;
        _blinkTimer.Interval = TimeSpan.FromSeconds(Random.Shared.Next(3, 7));
    }

    private sealed record ChatLogEntry(string Label, string Text, Brush Background);
    private sealed record ChatStatus(int Intimacy, string HumidityLevel, int SceneStrength,
        string Expression, bool IsSpeaking, int? HumidityIndex);
}
