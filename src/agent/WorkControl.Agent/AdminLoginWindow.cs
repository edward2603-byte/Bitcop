using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace WorkControl.Agent;

public sealed class AdminLoginWindow : Window
{
    private readonly TextBox _email = new();
    private readonly PasswordBox _password = new();
    private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly Button _submit = new() { Content = "Проверить", Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(10, 5, 10, 5) };

    public AdminLoginWindow(Window owner)
    {
        Owner = owner; Title = "Доступ администратора WorkControl"; Width = 400; SizeToContent = SizeToContent.Height; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = "Введите учётные данные администратора WorkControl. Проверка выполняется сервером; пароль не сохраняется.", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = "Электронная почта", Margin = new Thickness(0, 10, 0, 3) }); panel.Children.Add(_email);
        panel.Children.Add(new TextBlock { Text = "Пароль", Margin = new Thickness(0, 10, 0, 3) }); panel.Children.Add(_password);
        panel.Children.Add(_submit); panel.Children.Add(_message); Content = panel;
        _submit.Click += async (_, _) => await VerifyAsync();
    }

    private async Task VerifyAsync()
    {
        _submit.IsEnabled = false; _message.Text = "Проверка…";
        try
        {
            var url = AgentSettings.Load().ApiUrl.TrimEnd('/'); AgentSettings.EnsureApiUrl(url);
            using var handler = new HttpClientHandler { CookieContainer = new CookieContainer(), AllowAutoRedirect = false };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
            if (!await AdminAuthentication.VerifyAsync(client, url, _email.Text, _password.Password)) { _message.Text = "Не удалось войти как администратор. Проверьте учётные данные или повторите попытку позже."; return; }
            _password.Clear(); DialogResult = true;
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { _message.Text = "Не удалось проверить доступ. Проверьте настройки клиента, доступ к профилю и соединение с сервером."; }
        finally { _password.Clear(); _submit.IsEnabled = true; }
    }
}
