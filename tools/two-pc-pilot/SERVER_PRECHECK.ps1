$ErrorActionPreference = 'Stop'
$serverIp = '192.168.1.215'
$clientIp = '192.168.1.41'
$port = 27520

Write-Host 'WorkControl: предварительная проверка двух компьютеров'
Write-Host 'Проверка не изменяет сеть, сертификаты, брандмауэр или данные.'

$addresses = @(Get-NetIPAddress -AddressFamily IPv4 -ErrorAction Stop | Where-Object IPAddress -eq $serverIp)
if ($addresses.Count -ne 1) {
    Write-Host "ОШИБКА: адрес сервера $serverIp не найден однозначно. Автоматическая смена адреса запрещена."
    exit 1
}
$profiles = @(Get-NetConnectionProfile -InterfaceIndex $addresses[0].InterfaceIndex -ErrorAction Stop)
if ($profiles.Count -ne 1) {
    Write-Host 'ОШИБКА: не удалось однозначно определить профиль сети.'
    exit 1
}
Write-Host "Адрес сервера: $serverIp; адрес клиента: $clientIp; TCP: $port."
Write-Host "Профиль сети: $($profiles[0].NetworkCategory)."
if ($profiles[0].NetworkCategory -eq 'Public') {
    Write-Host 'ВНИМАНИЕ: для теста в общедоступном профиле требуется отдельный допуск по правилам организации.'
}
$listeners = @(Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue)
if ($listeners.Count -gt 0) {
    Write-Host "ОШИБКА: порт $port уже занят; PID: $(($listeners.OwningProcess | Sort-Object -Unique) -join ', '). Процессы не остановлены."
    exit 1
}
foreach ($name in @('dotnet', 'node', 'npm')) {
    if (-not (Get-Command $name -ErrorAction SilentlyContinue)) {
        Write-Host "ОШИБКА: не найден компонент $name."
        exit 1
    }
}
Write-Host 'Предварительная проверка завершена. Доступ между компьютерами ещё не проверен.'
