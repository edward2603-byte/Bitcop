using System.Net;
using System.Net.NetworkInformation;

Console.OutputEncoding = System.Text.Encoding.UTF8;
Console.WriteLine("WorkControl — предварительная проверка сервера");
Console.WriteLine("Проверка не меняет сеть, сертификаты, брандмауэр и данные.");

const string server = "192.168.1.215";
const string client = "192.168.1.41";
const int port = 27520;
try
{
    var interfaces = NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.GetIPProperties().UnicastAddresses
            .Any(a => a.Address.Equals(IPAddress.Parse(server))))
        .ToArray();
    if (interfaces.Length != 1)
    {
        Console.Error.WriteLine($"ОШИБКА: адрес {server} не найден однозначно. Настройки сети не изменены.");
        return 1;
    }

    Console.WriteLine($"Сервер: {server}; клиент: {client}; порт TCP: {port}.");
    var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners()
        .Where(endpoint => endpoint.Port == port).ToArray();
    if (listeners.Length > 0)
    {
        Console.Error.WriteLine($"ОШИБКА: порт {port} уже занят. Существующие процессы не остановлены.");
        return 1;
    }

    Console.WriteLine("Адрес сервера найден, порт не прослушивается.");
    Console.WriteLine("Сетевой профиль и разрешённость испытания нужно проверить отдельно.");
    Console.WriteLine("Соединение между компьютерами этой проверкой не подтверждается.");
    return 0;
}
catch (Exception error) when (error is NetworkInformationException or System.Net.Sockets.SocketException)
{
    Console.Error.WriteLine($"ОШИБКА проверки сети: {error.Message}");
    return 1;
}
