$ErrorActionPreference = 'Stop'
$serverName = 'workcontrol-pilot.test'
$serverIp = '192.168.1.215'
$port = 27520
$manifestPath = Join-Path $PSScriptRoot 'manifest.json'
if (-not (Test-Path -LiteralPath $manifestPath)) { throw 'Манифест не найден: полностью распакуйте клиентский архив.' }
$manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
if ($manifest.version -ne 1 -or $manifest.server -cne $serverName -or $manifest.serverIp -cne $serverIp -or $manifest.port -ne $port) {
    throw 'Параметры манифеста не совпадают с согласованным тестовым подключением.'
}
$base = [IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\') + '\'
$paths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($entry in $manifest.files) {
    if ([string]::IsNullOrWhiteSpace($entry.path) -or [IO.Path]::IsPathRooted($entry.path)) { throw 'Некорректный путь в манифесте.' }
    $fullPath = [IO.Path]::GetFullPath((Join-Path $base $entry.path))
    if (-not $fullPath.StartsWith($base, [StringComparison]::OrdinalIgnoreCase) -or -not $paths.Add($fullPath)) { throw 'Некорректный или повторный путь в манифесте.' }
    if (-not (Test-Path -LiteralPath $fullPath -PathType Leaf)) { throw "Не найден файл пакета: $($entry.path)." }
    if ((Get-Item -LiteralPath $fullPath -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Пакет содержит ссылку вместо файла.' }
    if ((Get-FileHash -LiteralPath $fullPath -Algorithm SHA256).Hash -ine $entry.sha256) { throw "Файл пакета изменён: $($entry.path)." }
}
$agentPath = [IO.Path]::GetFullPath((Join-Path $base 'agent\WorkControl.Agent.exe'))
$certificatePath = [IO.Path]::GetFullPath((Join-Path $base 'pilot-public.cer'))
if (-not $paths.Contains($agentPath) -or -not $paths.Contains($certificatePath) -or (Get-FileHash -LiteralPath $certificatePath -Algorithm SHA256).Hash -ine $manifest.certificateSha256) {
    throw 'Агент или открытый сертификат отсутствует в манифесте либо его отпечаток не совпадает.'
}
Write-Host "Отпечаток сертификата SHA-256: $($manifest.certificateSha256)"
Write-Host 'Сверьте отпечаток с показанным на сервере: манифест сам по себе не подтверждает подлинность.'
try { $resolved = @([Net.Dns]::GetHostAddresses($serverName) | ForEach-Object { $_.IPAddressToString }) } catch { throw 'Имя сервера не разрешается на этом компьютере.' }
if ($serverIp -notin $resolved) { throw "Имя $serverName указывает не на $serverIp. Проверьте настройки имени." }
$tcp = [Net.Sockets.TcpClient]::new()
try {
    $connection = $tcp.ConnectAsync($serverIp, $port)
    if (-not $connection.Wait(5000) -or -not $tcp.Connected) { throw 'timeout' }
} catch { throw "Сервер недоступен по TCP ${port}: сервер не запущен либо соединение блокируется." } finally { $tcp.Dispose() }
try {
    $request = [Net.HttpWebRequest]::Create("https://${serverName}:$port/health")
    $request.Proxy = $null
    $request.Timeout = 5000
    $response = $request.GetResponse()
    try { if ([int]$response.StatusCode -ne 200) { throw 'Unexpected status' } } finally { $response.Dispose() }
} catch { throw 'HTTPS-проверка не прошла. Проверьте доверие сертификату, имя и состояние сервера; ошибки сертификата не обходятся.' }
Write-Host 'TCP и HTTPS доступны; сертификат проверен Windows. Регистрация и передача событий ещё не проверены.'
