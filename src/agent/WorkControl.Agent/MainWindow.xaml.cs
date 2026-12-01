using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;

namespace WorkControl.Agent;

public partial class MainWindow : Window
{
    private readonly HttpClient _httpClient = new();
    private readonly LocalEventStore _store = new(Path.Combine(AgentProfile.DataDirectory, "agent-buffer.db"));
    private readonly AgentCredentialStore _credentialStore = new();
    private readonly ActivityOptions _activityOptions;
    private readonly AgentEventDispatcher _dispatcher;
    private readonly DispatcherTimer _heartbeatTimer;
    private readonly Guid _observationSessionId = Guid.NewGuid();
    private bool _isSending;
    private bool _monitoring;
    private volatile bool _locked;
    private bool _deliveryUnavailable;
    private bool _allowClose;

    public MainWindow()
    {
        InitializeComponent();
        if (AgentProfile.IsSyntheticPilot)
        {
            Title = "WorkControl — синтетический тест";
            DescriptionText.Text = "Тестовый режим: передаются только искусственные события. Реальная активность пользователя не измеряется.";
        }
        if (AgentProfile.IsRealPilot)
        {
            Title = "WorkControl — реальная активность: тест";
            DescriptionText.Text = "РЕАЛЬНЫЙ ТЕСТ: передаются состояние активности, простой и события блокировки и сна Windows. Сбор экранов, сайтов, нажатий клавиш и содержимого ввода отсутствует. Закройте окно для остановки.";
        }
        _store.Initialize();
        _deliveryUnavailable = _store.GetPending().LastOrDefault(x => x.EventType is "delivery.unavailable" or "delivery.restored")?.EventType == "delivery.unavailable";
        _activityOptions = ActivityOptions.Load();
        _dispatcher = new AgentEventDispatcher(_httpClient, _store);
        var settings = AgentSettings.Load();
        ApiUrlBox.Text = settings.ApiUrl;
        AgentIdBox.Text = settings.AgentId;

        _heartbeatTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _heartbeatTimer.Tick += async (_, _) => await SendControlEventAsync(isManual: false);
        Loaded += async (_, _) =>
        {
            if (AgentProfile.IsRealPilot && MessageBox.Show("Разрешить передачу состояния активности, длительности простоя и событий блокировки и сна на тестовый сервер? Для остановки закройте окно. Содержимое ввода и экраны не собираются.", "WorkControl — реальный тест", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            {
                Close();
                return;
            }
            _monitoring = true;
            if (!AgentProfile.IsSyntheticPilot)
            {
                try { SystemEvents.SessionSwitch += OnSessionSwitch; SystemEvents.PowerModeChanged += OnPowerModeChanged; }
                catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.ExternalException)
                {
                    SystemEvents.SessionSwitch -= OnSessionSwitch;
                    SystemEvents.PowerModeChanged -= OnPowerModeChanged;
                    DescriptionText.Text += " Внимание: уведомления Windows недоступны; блокировки и сон могут не фиксироваться.";
                }
            }
            if (HasCredential()) { QueueMarker("agent.start"); await SendControlEventAsync(isManual: false); }
            else StatusText.Text = "Введите одноразовый код, созданный администратором. Секрет агента будет защищён Windows DPAPI.";
            _heartbeatTimer.Start();
        };
        Closing += OnClosing;
        Closed += (_, _) => { _heartbeatTimer.Stop(); _monitoring = false; SystemEvents.SessionSwitch -= OnSessionSwitch; SystemEvents.PowerModeChanged -= OnPowerModeChanged; };
    }

    private bool HasCredential()
    {
        var settings = AgentSettings.Load();
        return settings.KeyId.HasValue && !string.IsNullOrWhiteSpace(_credentialStore.Load());
    }

    private async void EnrollButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isSending) return;
        _isSending = true;
        try
        {
            var apiUrl = ApiUrlBox.Text.Trim().TrimEnd('/');
            var code = EnrollmentCodeBox.Text.Trim();
            AgentSettings.EnsureApiUrl(apiUrl);
            if (string.IsNullOrWhiteSpace(code)) throw new InvalidOperationException("Введите одноразовый код подключения.");
            var enrolled = await _dispatcher.EnrollAsync(apiUrl, code);
            new AgentSettings(apiUrl, enrolled.AgentId, enrolled.DeviceId, enrolled.KeyId).Save();
            _credentialStore.Save(enrolled.Secret);
            QueueMarker("agent.start");
            AgentIdBox.Text = enrolled.AgentId;
            EnrollmentCodeBox.Clear();
            StatusText.Text = "Компьютер подключён и ожидает одобрения администратора. До одобрения телеметрия не принимается.";
        }
        catch (Exception error)
        {
            StatusText.Text = $"Подключение не выполнено: {error.Message}";
            MessageBox.Show(StatusText.Text, "WorkControl", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { _isSending = false; }
    }

    private async void SendButton_Click(object sender, RoutedEventArgs e) => await SendControlEventAsync(isManual: true);

    private async Task SendControlEventAsync(bool isManual)
    {
        if (_isSending) { if (isManual) MessageBox.Show("Отправка уже выполняется. Дождитесь её завершения.", "WorkControl", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        _isSending = true;
        var savedLocally = false;
        try
        {
            var settings = AgentSettings.Load();
            var secret = _credentialStore.Load();
            if (!settings.KeyId.HasValue || string.IsNullOrWhiteSpace(secret))
                throw new InvalidOperationException("Сначала подключите компьютер одноразовым кодом.");
            AgentSettings.EnsureApiUrl(settings.ApiUrl);

            var activity = _locked ? new ActivitySnapshot("unknown", 0, false) : AgentProfile.ReadActivity(_activityOptions);
            var activityEvent = new AgentControlEvent(
                Guid.NewGuid(), settings.AgentId, "activity.status", DateTimeOffset.UtcNow,
                JsonSerializer.Serialize(new { state = activity.State, idleSeconds = activity.IdleSeconds, longAbsence = activity.IsLongAbsence, testMode = AgentProfile.IsRealPilot ? "real" : AgentProfile.IsSyntheticPilot ? "synthetic" : "local", sessionId = _observationSessionId }));
            _store.Enqueue(activityEvent);
            savedLocally = true;
            await _dispatcher.FlushAsync(settings.ApiUrl, new AgentCredential(settings.KeyId.Value, secret));
            savedLocally = false;
            if (_deliveryUnavailable) { _deliveryUnavailable = false; QueueMarker("delivery.restored"); await _dispatcher.FlushAsync(settings.ApiUrl, new AgentCredential(settings.KeyId.Value, secret)); }

            var activityLabel = activity.State switch
            {
                "active" => "активен",
                "idle" when activity.IsLongAbsence => "длительное отсутствие",
                "idle" => "неактивен",
                _ => "не определён"
            };
            StatusText.Text = $"API доступен. Активность: {activityLabel}; простой {activity.IdleSeconds} с. Последнее сообщение: {DateTime.Now:HH:mm:ss}.";
            if (isManual)
                MessageBox.Show("Контрольное событие отправлено на сервер.", "WorkControl", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception error)
        {
            if (savedLocally && !_deliveryUnavailable && (error is TaskCanceledException || error is HttpRequestException { StatusCode: null })) { _deliveryUnavailable = true; QueueMarker("delivery.unavailable"); }
            StatusText.Text = savedLocally ? $"Доставка не завершена. Событие сохранено локально: {error.Message}" : $"Не удалось завершить операцию: {error.Message}";
            if (isManual) MessageBox.Show(StatusText.Text, "WorkControl", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { _isSending = false; }
    }

    private async void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_allowClose || !_monitoring) return;
        e.Cancel = true;
        _heartbeatTimer.Stop();
        QueueMarker("agent.stop");
        _monitoring = false;
        if (!_isSending)
        {
            try
            {
                var settings = AgentSettings.Load();
                var secret = _credentialStore.Load();
                if (settings.KeyId.HasValue && !string.IsNullOrEmpty(secret))
                {
                    AgentSettings.EnsureApiUrl(settings.ApiUrl);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await _dispatcher.FlushAsync(settings.ApiUrl, new AgentCredential(settings.KeyId.Value, secret), timeout.Token);
                }
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException or UnauthorizedAccessException or InvalidOperationException or JsonException or Microsoft.Data.Sqlite.SqliteException or System.Security.Cryptography.CryptographicException) { }
        }
        _allowClose = true;
        Close();
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock) { _locked = true; QueueMarker("system.lock"); }
        else if (e.Reason == SessionSwitchReason.SessionUnlock) { _locked = false; QueueMarker("system.unlock"); }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend) QueueMarker("system.suspend");
        else if (e.Mode == PowerModes.Resume) QueueMarker("system.resume");
    }

    private void QueueMarker(string eventType)
    {
        if (!_monitoring) return;
        try
        {
            var settings = AgentSettings.Load();
            if (!settings.KeyId.HasValue || string.IsNullOrEmpty(settings.AgentId)) return;
            var payload = JsonSerializer.Serialize(new { sessionId = _observationSessionId, testMode = AgentProfile.IsRealPilot ? "real" : AgentProfile.IsSyntheticPilot ? "synthetic" : "local" });
            _store.Enqueue(new AgentControlEvent(Guid.NewGuid(), settings.AgentId, eventType, DateTimeOffset.UtcNow, payload));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or JsonException or InvalidOperationException)
        {
            Dispatcher.BeginInvoke(() => StatusText.Text = "Не удалось сохранить системное событие. Проверьте очередь агента.");
        }
    }
}
