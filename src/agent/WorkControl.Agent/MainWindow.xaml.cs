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
    private readonly PeriodicActivityCapture _heartbeat;
    private readonly CancellationTokenSource _deliveryCancellation = new();
    private int _heartbeatUiPending;
    private readonly DispatcherTimer _idleTimer;
    private readonly Guid _observationSessionId = Guid.NewGuid();
    private readonly DateTimeOffset _sessionStartedUtc = DateTimeOffset.UtcNow;
    private readonly ActivityCaptureCoordinator _captureCoordinator;
    private volatile bool _monitoring;
    private volatile bool _locked;
    private bool _deliveryUnavailable;
    private bool _allowClose;
    private bool _closingInProgress;
    private IdlePeriod? _idlePeriod;
    private bool _questionOpen;
    private bool _systemEnding;
    private long _activityRequestNumber;
    private CancellationTokenSource? _activityCancellation;
    private DateTimeOffset? _lastSuccessfulSync;
    private DateTimeOffset? _lockStartedUtc;
    private DateTimeOffset? _suspendStartedUtc;
    private readonly System.Windows.Forms.NotifyIcon _trayIcon;
    private readonly System.Drawing.Icon _trayImage;
    private bool _exitRequested;
    private bool _diagnosticsUnlocked;
    private bool _checkingDiagnostics;

    public MainWindow()
    {
        InitializeComponent();
        _trayImage = TrayIconFactory.Create();
        _trayIcon = new System.Windows.Forms.NotifyIcon { Icon = _trayImage, Text = "WorkControl — сбор активности включён", Visible = true };
        var trayMenu = new System.Windows.Forms.ContextMenuStrip();
        trayMenu.Items.Add("Моя активность", null, (_, _) => ShowActivity());
        trayMenu.Items.Add("Завершить WorkControl (администратор)", null, (_, _) => RequestAdminExit());
        _trayIcon.ContextMenuStrip = trayMenu;
        _trayIcon.MouseClick += (_, args) => { if (args.Button == System.Windows.Forms.MouseButtons.Left) ShowActivity(); };
        Application.Current.SessionEnding += (_, _) => _systemEnding = true;
        if (AgentProfile.IsSyntheticPilot)
        {
            Title = "WorkControl — синтетический тест";
            DescriptionText.Text = "Тестовый режим: передаются только искусственные события. Реальная активность пользователя не измеряется.";
        }
        if (AgentProfile.IsRealPilot)
        {
            Title = "WorkControl — реальная активность: тест";
            DescriptionText.Text = "РЕАЛЬНЫЙ ТЕСТ: передаются состояние активности, простой и события блокировки и сна Windows. Сбор экранов, сайтов, нажатий клавиш и содержимого ввода отсутствует. Закрытие окна сворачивает программу в трей; остановка доступна в меню значка.";
        }
        _store.Initialize();
        _captureCoordinator = new ActivityCaptureCoordinator(_store);
        _idlePeriod = _store.GetPendingIdlePeriod();
        _deliveryUnavailable = _store.GetLastDeliveryEventType() == "delivery.unavailable";
        _activityOptions = ActivityOptions.Load();
        _dispatcher = new AgentEventDispatcher(_httpClient, _store);
        var settings = AgentSettings.Load();
        ApiUrlBox.Text = settings.ApiUrl;
        AgentIdBox.Text = settings.AgentId;

        _heartbeat = new PeriodicActivityCapture(TimeSpan.FromSeconds(ActivityOptions.SampleIntervalSeconds), CaptureHeartbeat,
            _ => PostCaptureError());
        _idleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _idleTimer.Tick += (_, _) => IdleTickGuard.Run(CheckLongIdle, () =>
        {
            _hasCredential = false;
            _credentialCheckAfter = DateTimeOffset.UtcNow.AddSeconds(5);
            StatusText.Text = "Не удалось прочитать профиль или локальную очередь. Проверьте доступ и свободное место.";
        });
        Loaded += async (_, _) =>
        {
            var managed = AgentProfile.IsRealPilot && ManagedStartup.IsConfiguredForCurrentUser();
            var automatic = (managed && ManagedStartup.HasConsent()) ||
                (!managed && Environment.GetCommandLineArgs().Contains("--autostart", StringComparer.Ordinal) && IsOurAutoStart());
            if (automatic) Hide();
            if (AgentProfile.IsRealPilot && !automatic && MessageBox.Show("Разрешить передачу состояния активности, длительности простоя и событий блокировки и сна на тестовый сервер и автоматический запуск при входе в Windows? После длительной неактивности требуется ответ. Завершение через меню значка доступно администратору WorkControl. Содержимое ввода и экраны не собираются.", "WorkControl — реальный тест", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            {
                Close();
                return;
            }
            if (AgentProfile.IsRealPilot && !automatic)
            {
                try { if (managed) ManagedStartup.RecordConsent(); else EnableAutoStart(); }
                catch (Exception error) when (error is UnauthorizedAccessException or IOException or System.Security.SecurityException or InvalidOperationException)
                {
                    System.Windows.MessageBox.Show("Автозапуск не настроен: " + error.Message, "WorkControl", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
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
            _heartbeat.Start();
            _idleTimer.Start();
            if (HasCredential()) { QueueMarker("agent.start"); await SendControlEventAsync(isManual: false); }
            else StatusText.Text = "Введите одноразовый код, созданный администратором. Секрет агента будет защищён Windows DPAPI.";
            await RefreshMyActivityAsync();
        };
        Closing += OnClosing;
        IsVisibleChanged += (_, _) => { if (!IsVisible) { ++_activityRequestNumber; _activityCancellation?.Cancel(); } };
        Closed += (_, _) => { _monitoring = false; _heartbeat.Stop(); _deliveryCancellation.Cancel(); _activityCancellation?.Cancel(); _httpClient.Dispose(); _trayIcon.Visible = false; _trayIcon.Dispose(); _trayImage.Dispose(); _idleTimer.Stop(); SystemEvents.SessionSwitch -= OnSessionSwitch; SystemEvents.PowerModeChanged -= OnPowerModeChanged; };
    }

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "WorkControlRealPilot";
    private static string AutoStartCommand()
    {
        var executable = Environment.ProcessPath;
        if (executable is null || !string.Equals(Path.GetFileName(executable), "WorkControl.Agent.exe", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Запустите упакованный WorkControl.Agent.exe.");
        return $"\"{executable}\" --real-pilot --autostart";
    }
    private static bool IsOurAutoStart()
    {
        try { using var key = Registry.CurrentUser.OpenSubKey(RunKey); return string.Equals(key?.GetValue(RunName) as string, AutoStartCommand(), StringComparison.OrdinalIgnoreCase); }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or System.Security.SecurityException or InvalidOperationException) { return false; }
    }
    private static void EnableAutoStart()
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey, true) ?? throw new InvalidOperationException("Нет доступа к настройке автозапуска.");
        key.SetValue(RunName, AutoStartCommand(), RegistryValueKind.String);
    }
    private void ShowActivity()
    {
        _diagnosticsUnlocked = false; MainTabs.SelectedItem = ActivityTab; Show(); WindowState = WindowState.Normal; Activate();
        if (_monitoring) _ = RefreshMyActivityAsync();
    }
    private void RequestAdminExit()
    {
        if (_questionOpen) { _trayIcon.ShowBalloonTip(3000, "WorkControl", "Сначала сохраните ответ на открытый вопрос.", System.Windows.Forms.ToolTipIcon.Info); return; }
        var wasVisible = IsVisible;
        if (!wasVisible) ShowActivity();
        if (new AdminLoginWindow(this).ShowDialog() == true) { _exitRequested = true; Close(); }
        else if (!wasVisible) Hide();
    }
    private void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.Source, MainTabs) && ReferenceEquals(MainTabs.SelectedItem, ActivityTab) && !_checkingDiagnostics) _diagnosticsUnlocked = false;
        if (!IsLoaded || !ReferenceEquals(e.Source, MainTabs) || !ReferenceEquals(MainTabs.SelectedItem, DiagnosticsTab) || _diagnosticsUnlocked || _checkingDiagnostics) return;
        _checkingDiagnostics = true;
        MainTabs.SelectedItem = ActivityTab;
        try { if (new AdminLoginWindow(this).ShowDialog() == true) { _diagnosticsUnlocked = true; MainTabs.SelectedItem = DiagnosticsTab; } }
        finally { _checkingDiagnostics = false; }
    }

    private bool HasCredential()
    {
        // The one-second idle timer must not read JSON and decrypt DPAPI every tick.
        // Sending/enrollment still read and validate the actual credential.
        if (DateTimeOffset.UtcNow < _credentialCheckAfter) return _hasCredential;
        var (settings, secret) = ReadCredentialProfile();
        _hasCredential = settings.KeyId.HasValue && !string.IsNullOrWhiteSpace(secret);
        _credentialCheckAfter = DateTimeOffset.UtcNow.AddSeconds(30);
        return _hasCredential;
    }

    private bool _hasCredential;
    private DateTimeOffset _credentialCheckAfter;

    private (AgentSettings Settings, string? Secret) ReadCredentialProfile() =>
        ProfileRegistration.Read(AgentProfile.DataDirectory, () => (AgentSettings.LoadWithoutRecovery(), _credentialStore.LoadWithoutRecovery()));

    private async void EnrollButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_captureCoordinator.TryBeginExclusive()) return;
        try
        {
            var apiUrl = ApiUrlBox.Text.Trim().TrimEnd('/');
            var code = EnrollmentCodeBox.Text.Trim();
            AgentSettings.EnsureApiUrl(apiUrl);
            if (string.IsNullOrWhiteSpace(code)) throw new InvalidOperationException("Введите одноразовый код подключения.");
            var enrolled = await _dispatcher.EnrollAsync(apiUrl, code);
            var settingsBytes = JsonSerializer.SerializeToUtf8Bytes(new AgentSettings(apiUrl, enrolled.AgentId, enrolled.DeviceId, enrolled.KeyId), new JsonSerializerOptions { WriteIndented = true });
            var protectedSecret = System.Security.Cryptography.ProtectedData.Protect(System.Text.Encoding.UTF8.GetBytes(enrolled.Secret), null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
            try { await Task.Run(() => ProfileRegistration.Commit(AgentProfile.DataDirectory, settingsBytes, protectedSecret, allowOverwrite: true)); }
            finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(protectedSecret); }
            _credentialCheckAfter = default;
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
        finally { _captureCoordinator.Complete(); }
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
        var dialog = new ExplanationWindow(shown, async answer =>
        {
            var answeredAt = DateTimeOffset.UtcNow;
            var answered = shown with { Status = "answered", Text = answer, AnsweredAtUtc = answeredAt };
            await Task.Run(() => _store.SaveIdlePeriod(answered, answeredAt));
            _idlePeriod = null;
            StatusText.Text = "Ответ сохранён локально и будет отправлен при следующей связи.";
            return true;
        }, () => _systemEnding) { Owner = this };
        dialog.ShowDialog();
    }

    private ActivitySnapshot CaptureSample(AgentSettings settings)
    {
        var activity = _locked ? new ActivitySnapshot("unknown", 0, false) : AgentProfile.ReadActivity(_activityOptions);
        var at = DateTimeOffset.UtcNow;
        _store.Enqueue(new AgentControlEvent(Guid.NewGuid(), settings.AgentId, "activity.status", at,
            JsonSerializer.Serialize(new { state = activity.State, idleSeconds = activity.IdleSeconds,
                longAbsence = activity.IsLongAbsence, testMode = AgentProfile.IsRealPilot ? "real" : AgentProfile.IsSyntheticPilot ? "synthetic" : "local",
                sessionId = _observationSessionId, sampleIntervalSeconds = ActivityOptions.SampleIntervalSeconds })));
        return activity;
    }

    private void CaptureHeartbeat()
    {
        if (!_monitoring) return;
        var (settings, secret) = ReadCredentialProfile();
        if (!settings.KeyId.HasValue || string.IsNullOrWhiteSpace(secret)) return;
        AgentSettings.EnsureApiUrl(settings.ApiUrl);
        var activity = CaptureSample(settings);
        // A blocked UI or network may delay delivery, but not the next sample.
        // Coalesce UI notifications as well as timer ticks: at most one is queued.
        PostHeartbeatUi(() => SendControlEventAsync(false, activity));
    }

    private void PostCaptureError()
    {
        PostHeartbeatUi(() =>
        {
            StatusText.Text = "Не удалось сохранить замер. Проверьте локальную очередь и свободное место.";
            return Task.CompletedTask;
        });
    }

    private void PostHeartbeatUi(Func<Task> update)
    {
        if (!_monitoring || Dispatcher.HasShutdownStarted ||
            Interlocked.CompareExchange(ref _heartbeatUiPending, 1, 0) != 0) return;
        try
        {
            var operation = Dispatcher.BeginInvoke(new Action(async () =>
            {
                try { if (_monitoring) await update(); }
                finally { Interlocked.Exchange(ref _heartbeatUiPending, 0); }
            }));
            if (operation.Status == DispatcherOperationStatus.Aborted) Interlocked.Exchange(ref _heartbeatUiPending, 0);
        }
        catch { Interlocked.Exchange(ref _heartbeatUiPending, 0); throw; }
    }

    private async Task SendControlEventAsync(bool isManual, ActivitySnapshot? captured = null)
    {
        var savedLocally = captured is not null;
        var ownsDelivery = false;
        try
        {
            var (settings, secret) = ReadCredentialProfile();
            if (!settings.KeyId.HasValue || string.IsNullOrWhiteSpace(secret))
                throw new InvalidOperationException("Сначала подключите компьютер одноразовым кодом.");
            AgentSettings.EnsureApiUrl(settings.ApiUrl);

            var activity = captured ?? await Task.Run(() => CaptureSample(settings), _deliveryCancellation.Token);
            ownsDelivery = _captureCoordinator.TryBeginExclusive();
            savedLocally = true;
            if (!ownsDelivery)
            {
                if (isManual) MessageBox.Show("Событие сохранено. Отправка уже выполняется.", "WorkControl", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            await Task.Run(() => _dispatcher.FlushAsync(settings.ApiUrl, new AgentCredential(settings.KeyId.Value, secret), _deliveryCancellation.Token));
            savedLocally = false;
            if (_deliveryUnavailable) { _deliveryUnavailable = false; QueueMarker("delivery.restored"); await Task.Run(() => _dispatcher.FlushAsync(settings.ApiUrl, new AgentCredential(settings.KeyId.Value, secret), _deliveryCancellation.Token)); }
            _lastSuccessfulSync = DateTimeOffset.Now;
            if (isManual || HistoryDate.SelectedDate is null || HistoryDate.SelectedDate.Value.Date == DateTime.Today)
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
            if (_deliveryCancellation.IsCancellationRequested) return;
            if (savedLocally && !_deliveryUnavailable && (error is TaskCanceledException || error is HttpRequestException { StatusCode: null })) { _deliveryUnavailable = true; QueueMarker("delivery.unavailable"); }
            StatusText.Text = savedLocally ? $"Доставка не завершена. Событие сохранено локально: {error.Message}" : $"Не удалось завершить операцию: {error.Message}";
            var pendingMessage = "Состояние локальной очереди неизвестно.";
            try { pendingMessage = $"Есть несинхронизированные события: {_store.GetPendingCount()}."; }
            catch (Exception queueError) when (queueError is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException) { }
            SyncText.Text = $"Сервер недоступен или доставка не завершена. {pendingMessage} Последняя синхронизация: {_lastSuccessfulSync?.ToString("dd.MM.yyyy HH:mm:ss") ?? "нет данных"}. Сводка может устареть.";
            if (isManual) MessageBox.Show(StatusText.Text, "WorkControl", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { if (ownsDelivery) _captureCoordinator.Complete(); }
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
        if (!IsVisible || WindowState == WindowState.Minimized || _locked || MainTabs.SelectedItem != ActivityTab) return;
        _activityCancellation?.Cancel();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _activityCancellation = cancellation;
        var requestNumber = ++_activityRequestNumber;
        try
        {
            var (settings, secret) = ReadCredentialProfile();
            if (!settings.KeyId.HasValue || string.IsNullOrEmpty(secret)) { SyncText.Text = "Подключите этот компьютер и дождитесь одобрения администратора."; return; }
            var selected = HistoryDate.SelectedDate is { } date ? DateOnly.FromDateTime(date) : (DateOnly?)null;
            var data = await MyActivityClient.LoadAsync(_httpClient, settings.ApiUrl, new(settings.KeyId.Value, secret), selected, cancellation.Token);
            if (requestNumber != _activityRequestNumber) return;
            var pending = await Task.Run(() => _store.GetPendingCount(), cancellation.Token);
            if (requestNumber != _activityRequestNumber || cancellation.IsCancellationRequested) return;
            SyncText.Text = $"Серверная сводка. Ожидают отправки: {pending}. Последняя синхронизация: {_lastSuccessfulSync?.ToString("dd.MM.yyyy HH:mm:ss") ?? "нет данных"}." + (pending > 0 ? " Есть несинхронизированные события; сводка неполная." : "");
            var zone = data.Timeline.TimeZone is { Length: > 0 } id ? TimeZoneInfo.FindSystemTimeZoneById(id) : TimeZoneInfo.Utc;
            string Stamp(DateTimeOffset? value) => value.HasValue ? TimeZoneInfo.ConvertTime(value.Value, zone).ToString("dd.MM.yyyy HH:mm:ss") : "нет данных";
            static string Duration(long seconds) => $"{seconds / 3600} ч {(seconds % 3600) / 60:00} мин {seconds % 60:00} с";
            static string Label(string kind) => kind switch { "active" => "Активность", "idle" => "Неактивность", _ => "Неактивность по правилу (сигналов нет)" };
            SummaryText.Text = $"Текущее состояние: {(data.ActivityState == "Нет данных" ? "Неактивность по правилу (сигналов нет)" : data.ActivityState)}\nАктивность за компьютером: {Duration(data.ActiveSeconds)}\nНеактивность, включая периоды без сигналов: {Duration(data.IdleSeconds + data.UnknownSeconds)}\nПервый сигнал: {Stamp(data.FirstSignalUtc)}; последний сигнал: {Stamp(data.LastSignalUtc)}";
            ZoneText.Text = $"Часовой пояс сервера: {zone.Id}. Времена сигналов и интервалы — технические оценки.";
            var segments = data.Timeline.Segments;
            SegmentsList.ItemsSource = segments.Select(x => $"{Stamp(x.StartUtc)} — {Stamp(x.EndUtc)} · {Label(x.Kind)} · {Duration((long)(x.EndUtc - x.StartUtc).TotalSeconds)}").ToList();
            TimelineCanvas.Children.Clear();
            // Future time stays empty; local calendar days can have 23 or 25 hours.
            var total = TimelineScale.DurationSeconds(data.Timeline.StartUtc, data.Timeline.EndUtc, data.Timeline.FullDayEndUtc);
            if (total > 0) foreach (var segment in segments)
            {
                var rectangle = new Rectangle { Width = Math.Max(0, 960 * (segment.EndUtc - segment.StartUtc).TotalSeconds / total), Height = 28,
                    Fill = segment.Kind switch { "active" => Brushes.ForestGreen, _ => Brushes.Goldenrod },
                    ToolTip = $"{Stamp(segment.StartUtc)} — {Stamp(segment.EndUtc)}: {Label(segment.Kind)}" };
                Canvas.SetLeft(rectangle, 960 * (segment.StartUtc - data.Timeline.StartUtc).TotalSeconds / total);
                Canvas.SetTop(rectangle, 20);
                TimelineCanvas.Children.Add(rectangle);
            }
            if (total > 0) for (var elapsed = 0d; elapsed < total; elapsed += 3600)
            {
                var tick = data.Timeline.StartUtc.AddSeconds(elapsed);
                var label = new TextBlock { Text = TimeZoneInfo.ConvertTime(tick, zone).ToString("HH:mm"), FontSize = 10 };
                Canvas.SetLeft(label, 960 * elapsed / total);
                TimelineCanvas.Children.Add(label);
            }
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException or InvalidOperationException or JsonException or TimeZoneNotFoundException or InvalidTimeZoneException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (requestNumber == _activityRequestNumber) SyncText.Text = $"Сводка недоступна или устарела. Проверьте соединение и одобрение устройства. Последняя синхронизация: {_lastSuccessfulSync?.ToString("dd.MM.yyyy HH:mm:ss") ?? "нет данных"}.";
        }
        finally { if (ReferenceEquals(_activityCancellation, cancellation)) _activityCancellation = null; }
    }

    private async void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_systemEnding) return;
        if (!_exitRequested && _monitoring) { e.Cancel = true; _diagnosticsUnlocked = false; MainTabs.SelectedItem = ActivityTab; Hide(); return; }
        if (_allowClose || !_monitoring) return;
        e.Cancel = true;
        if (_closingInProgress) return;
        _closingInProgress = true;
        _heartbeat.Stop();
        _deliveryCancellation.Cancel();
        try { await _heartbeat.Completion.WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (TimeoutException) { /* A stalled disk must not prevent Windows shutdown. */ }
        QueueMarker("agent.stop");
        _monitoring = false;
        if (!_captureCoordinator.IsBusy)
        {
            try
            {
                var (settings, secret) = ReadCredentialProfile();
                if (settings.KeyId.HasValue && !string.IsNullOrEmpty(secret))
                {
                    AgentSettings.EnsureApiUrl(settings.ApiUrl);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await Task.Run(() => _dispatcher.FlushAsync(settings.ApiUrl, new AgentCredential(settings.KeyId.Value, secret), timeout.Token));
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
            Dispatcher.BeginInvoke(() => { _lockStartedUtc = at; _diagnosticsUnlocked = false; MainTabs.SelectedItem = ActivityTab; });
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
        IdleTickGuard.Run(() =>
        {
            if (end <= start || (end - start).TotalSeconds <= _activityOptions.LongAbsenceThresholdSeconds || _idlePeriod is not null || !HasCredential()) return;
            var settings = AgentSettings.Load();
            var period = new IdlePeriod(Guid.NewGuid(), _observationSessionId, settings.AgentId, AgentProfile.IsRealPilot ? "real" : "local", start, end, false, null, null, "pending", null);
            _store.SaveIdlePeriod(period, end);
            _idlePeriod = period;
        }, () => StatusText.Text = "Не удалось сохранить период неактивности.");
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
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException or System.Security.Cryptography.CryptographicException or Microsoft.Data.Sqlite.SqliteException or JsonException or InvalidOperationException)
        {
            Dispatcher.BeginInvoke(() => StatusText.Text = "Не удалось сохранить системное событие. Проверьте очередь агента.");
        }
    }
}
