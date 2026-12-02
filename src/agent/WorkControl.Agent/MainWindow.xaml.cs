using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Controls;
using System.Windows.Media;
using Rectangle = System.Windows.Shapes.Rectangle;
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
    private readonly DispatcherTimer _idleTimer;
    private readonly Guid _observationSessionId = Guid.NewGuid();
    private readonly DateTimeOffset _sessionStartedUtc = DateTimeOffset.UtcNow;
    private bool _isSending;
    private bool _monitoring;
    private volatile bool _locked;
    private bool _deliveryUnavailable;
    private bool _allowClose;
    private IdlePeriod? _idlePeriod;
    private bool _questionOpen;
    private bool _systemEnding;
    private long _activityRequestNumber;
    private DateTimeOffset? _lastSuccessfulSync;
    private DateTimeOffset? _lockStartedUtc;
    private DateTimeOffset? _suspendStartedUtc;

    public MainWindow()
    {
        InitializeComponent();
        Application.Current.SessionEnding += (_, _) => _systemEnding = true;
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
        _idlePeriod = _store.GetPendingIdlePeriod();
        _deliveryUnavailable = _store.GetPending().LastOrDefault(x => x.EventType is "delivery.unavailable" or "delivery.restored")?.EventType == "delivery.unavailable";
        _activityOptions = ActivityOptions.Load();
        _dispatcher = new AgentEventDispatcher(_httpClient, _store);
        var settings = AgentSettings.Load();
        ApiUrlBox.Text = settings.ApiUrl;
        AgentIdBox.Text = settings.AgentId;

        _heartbeatTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _heartbeatTimer.Tick += async (_, _) => await SendControlEventAsync(isManual: false);
        _idleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _idleTimer.Tick += (_, _) => CheckLongIdle();
        Loaded += async (_, _) =>
        {
            if (AgentProfile.IsRealPilot && MessageBox.Show("Разрешить передачу состояния активности, длительности простоя и событий блокировки и сна на тестовый сервер? После длительной неактивности окно вопроса закрывается только после сохранения ответа, доступного администратору. Для остановки агента закройте его окно. Содержимое ввода и экраны не собираются.", "WorkControl — реальный тест", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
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
            _idleTimer.Start();
            await RefreshMyActivityAsync();
        };
        Closing += OnClosing;
        Closed += (_, _) => { _heartbeatTimer.Stop(); _idleTimer.Stop(); _monitoring = false; SystemEvents.SessionSwitch -= OnSessionSwitch; SystemEvents.PowerModeChanged -= OnPowerModeChanged; };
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

    private void CheckLongIdle()
    {
        if (!_monitoring || AgentProfile.IsSyntheticPilot || _locked || _questionOpen || !HasCredential()) return;
        var snapshot = AgentProfile.ReadActivity(_activityOptions);
        if (IdleQuestionPolicy.ThresholdExceeded(snapshot.IdleSeconds, _activityOptions) && _idlePeriod is null)
        {
            var now = DateTimeOffset.UtcNow;
            var estimatedStart = now.AddSeconds(-snapshot.IdleSeconds);
            var settings = AgentSettings.Load();
            var candidate = new IdlePeriod(Guid.NewGuid(), _observationSessionId, settings.AgentId,
                AgentProfile.IsRealPilot ? "real" : "local", estimatedStart >= _sessionStartedUtc ? estimatedStart : null,
                null, true, null, null, "pending", null);
            try { _store.SaveIdlePeriod(candidate, now); _idlePeriod = candidate; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException) { StatusText.Text = "Не удалось сохранить период неактивности."; }
        }
        if (_idlePeriod is null || snapshot.State != "active") return;
        _questionOpen = true;
        try { ShowExplanation(_idlePeriod); }
        finally { _questionOpen = false; }
    }

    private void ShowExplanation(IdlePeriod period)
    {
        var now = DateTimeOffset.UtcNow;
        var shown = period with { EndUtc = period.EndUtc ?? (period.SessionId == _observationSessionId ? now : null), ShownAtUtc = period.ShownAtUtc ?? now };
        try { _store.SaveIdlePeriod(shown, now); _idlePeriod = shown; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException) { StatusText.Text = "Не удалось сохранить вопрос о неактивности."; return; }
        var dialog = new ExplanationWindow(shown, answer =>
        {
            var answeredAt = DateTimeOffset.UtcNow;
            var answered = shown with { Status = "answered", Text = answer, AnsweredAtUtc = answeredAt };
            _store.SaveIdlePeriod(answered, answeredAt);
            _idlePeriod = null;
            StatusText.Text = "Ответ сохранён локально и будет отправлен при следующей связи.";
            return true;
        }, () => _systemEnding) { Owner = this };
        dialog.ShowDialog();
    }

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
            _lastSuccessfulSync = DateTimeOffset.Now;
            await RefreshMyActivityAsync();

            var activityLabel = activity.State switch
            {
                "active" => "активен",
                "idle" when activity.IsLongAbsence => "длительная неактивность",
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
            var pendingMessage = "Состояние локальной очереди неизвестно.";
            try { pendingMessage = $"Есть несинхронизированные события: {_store.GetPending().Count}."; }
            catch (Exception queueError) when (queueError is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException) { }
            SyncText.Text = $"Сервер недоступен или доставка не завершена. {pendingMessage} Последняя синхронизация: {_lastSuccessfulSync?.ToString("dd.MM.yyyy HH:mm:ss") ?? "нет данных"}. Сводка может устареть.";
            if (isManual) MessageBox.Show(StatusText.Text, "WorkControl", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { _isSending = false; }
    }

    private async void HistoryDate_Changed(object sender, SelectionChangedEventArgs e)
    {
        SummaryText.Text = "Загрузка выбранного дня…";
        SegmentsList.ItemsSource = null;
        TimelineCanvas.Children.Clear();
        if (_monitoring) await RefreshMyActivityAsync();
    }

    private async void Today_Click(object sender, RoutedEventArgs e)
    {
        HistoryDate.SelectedDate = null;
        await RefreshMyActivityAsync();
    }

    private async Task RefreshMyActivityAsync()
    {
        var requestNumber = ++_activityRequestNumber;
        try
        {
            var settings = AgentSettings.Load();
            var secret = _credentialStore.Load();
            if (!settings.KeyId.HasValue || string.IsNullOrEmpty(secret)) { SyncText.Text = "Подключите этот компьютер и дождитесь одобрения администратора."; return; }
            var selected = HistoryDate.SelectedDate is { } date ? DateOnly.FromDateTime(date) : (DateOnly?)null;
            var data = await MyActivityClient.LoadAsync(_httpClient, settings.ApiUrl, new(settings.KeyId.Value, secret), selected);
            if (requestNumber != _activityRequestNumber) return;
            var pending = _store.GetPending().Count;
            SyncText.Text = $"Серверная сводка. Ожидают отправки: {pending}. Последняя синхронизация: {_lastSuccessfulSync?.ToString("dd.MM.yyyy HH:mm:ss") ?? "нет данных"}." + (pending > 0 ? " Есть несинхронизированные события; сводка неполная." : "");
            var zone = data.Timeline.TimeZone is { Length: > 0 } id ? TimeZoneInfo.FindSystemTimeZoneById(id) : TimeZoneInfo.Utc;
            string Stamp(DateTimeOffset? value) => value.HasValue ? TimeZoneInfo.ConvertTime(value.Value, zone).ToString("dd.MM.yyyy HH:mm:ss") : "нет данных";
            static string Duration(long seconds) => $"{seconds / 3600} ч {(seconds % 3600) / 60:00} мин {seconds % 60:00} с";
            static string Label(string kind) => kind switch { "active" => "Активность", "idle" => "Неактивность", _ => "Нет данных" };
            SummaryText.Text = $"Текущее состояние: {data.ActivityState}\nАктивность за компьютером: {Duration(data.ActiveSeconds)}\nНеактивность: {Duration(data.IdleSeconds)}\nНет данных: {Duration(data.UnknownSeconds)}\nПервый сигнал: {Stamp(data.FirstSignalUtc)}; последний сигнал: {Stamp(data.LastSignalUtc)}";
            ZoneText.Text = $"Часовой пояс сервера: {zone.Id}. Времена сигналов и интервалы — технические оценки.";
            var segments = data.Timeline.Segments;
            SegmentsList.ItemsSource = segments.Select(x => $"{Stamp(x.StartUtc)} — {Stamp(x.EndUtc)} · {Label(x.Kind)} · {Duration((long)(x.EndUtc - x.StartUtc).TotalSeconds)}").ToList();
            TimelineCanvas.Children.Clear();
            var total = (data.Timeline.EndUtc - data.Timeline.StartUtc).TotalSeconds;
            if (total > 0) foreach (var segment in segments)
            {
                var rectangle = new Rectangle { Width = Math.Max(0, 720 * (segment.EndUtc - segment.StartUtc).TotalSeconds / total), Height = 28,
                    Fill = segment.Kind switch { "active" => Brushes.ForestGreen, "idle" => Brushes.Goldenrod, _ => Brushes.LightGray },
                    ToolTip = $"{Stamp(segment.StartUtc)} — {Stamp(segment.EndUtc)}: {Label(segment.Kind)}" };
                Canvas.SetLeft(rectangle, 720 * (segment.StartUtc - data.Timeline.StartUtc).TotalSeconds / total);
                TimelineCanvas.Children.Add(rectangle);
            }
            if (total > 0) foreach (var marker in data.Timeline.ReferenceMarkers ?? [])
            {
                var line = new Rectangle { Width = 2, Height = 34, Fill = Brushes.RoyalBlue, ToolTip = $"Справочная отметка: {Stamp(marker.TimeUtc)}" };
                Canvas.SetLeft(line, 720 * (marker.TimeUtc - data.Timeline.StartUtc).TotalSeconds / total);
                TimelineCanvas.Children.Add(line);
            }
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException or InvalidOperationException or JsonException or TimeZoneNotFoundException or InvalidTimeZoneException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (requestNumber == _activityRequestNumber) SyncText.Text = $"Сводка недоступна или устарела. Проверьте соединение и одобрение устройства. Последняя синхронизация: {_lastSuccessfulSync?.ToString("dd.MM.yyyy HH:mm:ss") ?? "нет данных"}.";
        }
    }

    private async void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_systemEnding) return;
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
        if (e.Reason == SessionSwitchReason.SessionLock)
        {
            var at = DateTimeOffset.UtcNow; _locked = true; QueueMarker("system.lock");
            Dispatcher.BeginInvoke(() => _lockStartedUtc = at);
        }
        else if (e.Reason == SessionSwitchReason.SessionUnlock)
        {
            var at = DateTimeOffset.UtcNow; _locked = false; QueueMarker("system.unlock");
            Dispatcher.BeginInvoke(() =>
            {
                if (_lockStartedUtc is { } start) RecordKnownInactive(start, at);
                _lockStartedUtc = null;
            });
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            var at = DateTimeOffset.UtcNow; QueueMarker("system.suspend");
            Dispatcher.BeginInvoke(() => _suspendStartedUtc = at);
        }
        else if (e.Mode == PowerModes.Resume)
        {
            var at = DateTimeOffset.UtcNow; QueueMarker("system.resume");
            Dispatcher.BeginInvoke(() => { if (_suspendStartedUtc is { } start) RecordKnownInactive(start, at); _suspendStartedUtc = null; });
        }
    }

    private void RecordKnownInactive(DateTimeOffset start, DateTimeOffset end)
    {
        if (end <= start || (end - start).TotalSeconds <= _activityOptions.LongAbsenceThresholdSeconds || _idlePeriod is not null || !HasCredential()) return;
        var settings = AgentSettings.Load();
        var period = new IdlePeriod(Guid.NewGuid(), _observationSessionId, settings.AgentId, AgentProfile.IsRealPilot ? "real" : "local", start, end, false, null, null, "pending", null);
        try { _store.SaveIdlePeriod(period, end); _idlePeriod = period; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException) { StatusText.Text = "Не удалось сохранить период неактивности."; }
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
