using System.Windows;

namespace WorkControl.Agent;

public partial class ExplanationWindow : Window
{
    private readonly Func<string, Task<bool>> _save;
    private readonly Func<bool> _systemEnding;
    private bool _saved;
    private bool _saving;

    public ExplanationWindow(IdlePeriod period, Func<string, Task<bool>> save, Func<bool> systemEnding)
    {
        InitializeComponent();
        _save = save;
        _systemEnding = systemEnding;
        var start = period.StartUtc?.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss") ?? "неизвестно";
        var end = period.EndUtc?.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss") ?? "неизвестно";
        var duration = period.StartUtc is { } from && period.EndUtc is { } to && to >= from ? $"; длительность: {to - from:dd\\.hh\\:mm\\:ss}" : "; длительность неизвестна";
        PeriodText.Text = $"Начало: {start}; окончание: {end}{duration}. {(period.Approximate ? "Границы приблизительные." : "")}";
        Loaded += (_, _) => AnswerBox.Focus();
        Closing += (_, e) => { if (!IdleQuestionPolicy.CanClose(_saved, _systemEnding())) e.Cancel = true; };
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) WindowState = WindowState.Maximized; };
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_saving || _saved) return;
        var answer = AnswerBox.Text.Trim();
        if (!IdleQuestionPolicy.ValidAnswer(answer)) { ErrorText.Text = "Введите непустой ответ длиной не более 1000 символов."; return; }
        _saving = true;
        SaveButton.IsEnabled = false;
        AnswerBox.IsEnabled = false;
        try
        {
            if (!await _save(answer)) { ErrorText.Text = "Не удалось сохранить ответ. Обратитесь к администратору или в ИТ."; return; }
            _saved = true;
            Close();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        { ErrorText.Text = "Не удалось сохранить ответ на компьютере. Повторите попытку или обратитесь в ИТ."; }
        finally { _saving = false; SaveButton.IsEnabled = true; AnswerBox.IsEnabled = true; }
    }
}
