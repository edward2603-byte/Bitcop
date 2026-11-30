param(
    [Parameter(Mandatory)][string]$BuildPath,
    [Parameter(Mandatory)][string]$PublicCertificatePath,
    [Parameter(Mandatory)][string]$OutputZip
)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$buildRoot = [IO.Path]::GetFullPath((Join-Path $repo 'release\two-pc-pilot\builds')).TrimEnd('\') + '\'
$build = (Resolve-Path -LiteralPath $BuildPath -ErrorAction Stop).Path.TrimEnd('\') + '\'
if (-not $build.StartsWith($buildRoot, [StringComparison]::OrdinalIgnoreCase)) { throw 'Пакет должен собираться из отдельного каталога сборок WorkControl.' }
$buildItem = Get-Item -LiteralPath $build -Force
if ($buildItem.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Каталог сборки не должен быть ссылкой.' }
$client = (Resolve-Path -LiteralPath (Join-Path $build 'client') -ErrorAction Stop).Path
$clientItem = Get-Item -LiteralPath $client -Force
if ($clientItem.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Каталог клиента не должен быть ссылкой.' }
$output = [IO.Path]::GetFullPath($OutputZip)
if (-not $output.StartsWith($buildRoot, [StringComparison]::OrdinalIgnoreCase)) { throw 'ZIP должен находиться в каталоге сборок WorkControl.' }
if ($output.StartsWith($client.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'ZIP не должен находиться внутри клиентского каталога.' }
if (Test-Path -LiteralPath $output) { throw 'Файл ZIP уже существует; перезапись не разрешена.' }
if (-not (Test-Path -LiteralPath (Join-Path $client 'agent\WorkControl.Agent.exe'))) { throw 'Автономный агент отсутствует.' }
if (-not (Test-Path -LiteralPath (Join-Path $client 'CLIENT_START.cmd'))) { throw 'Сценарий запуска клиента отсутствует.' }
$certificateFile = (Resolve-Path -LiteralPath $PublicCertificatePath -ErrorAction Stop).Path
if ([Security.Cryptography.X509Certificates.X509Certificate2]::GetCertContentType($certificateFile) -ne [Security.Cryptography.X509Certificates.X509ContentType]::Cert) { throw 'Нужен файл открытого сертификата в формате CER.' }
$certificate = [Security.Cryptography.X509Certificates.X509Certificate2]::new($certificateFile)
try {
    if ($certificate.HasPrivateKey) { throw 'В клиентский пакет можно поместить только открытый сертификат.' }
    $publicCertificate = $certificate.Export([Security.Cryptography.X509Certificates.X509ContentType]::Cert)
} finally { $certificate.Dispose() }
$clientCert = Join-Path $client 'pilot-public.cer'
$manifestPath = Join-Path $client 'manifest.json'
if ((Test-Path -LiteralPath $clientCert) -or (Test-Path -LiteralPath $manifestPath)) { throw 'Клиентский каталог уже содержит сертификат или манифест; перезапись запрещена.' }
$items = @(Get-ChildItem -LiteralPath $client -Force -Recurse)
if (@($items | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }).Count) { throw 'Клиентский каталог содержит ссылку; создание пакета остановлено.' }
$forbidden = @($items | Where-Object { -not $_.PSIsContainer -and ($_.Name -match '(?i)\.(pfx|p12|key|db|sqlite|sqlite3)$' -or $_.Name -match '(?i)(-wal|-shm|credential|password|secret)') })
if ($forbidden.Count) { throw 'В клиентской сборке обнаружены запрещённые файлы; ZIP не создан.' }
[IO.File]::WriteAllBytes($clientCert, $publicCertificate)
$certificateSha256 = (Get-FileHash -LiteralPath $clientCert -Algorithm SHA256).Hash
$base = $client.TrimEnd('\') + '\'
$files = @(Get-ChildItem -LiteralPath $client -File -Force -Recurse | Sort-Object FullName | ForEach-Object {
    [ordered]@{ path = $_.FullName.Substring($base.Length).Replace('\','/'); sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
})
$manifest = [ordered]@{ version = 1; server = 'workcontrol-pilot.test'; serverIp = '192.168.1.215'; port = 27520; certificateSha256 = $certificateSha256; files = $files }
[IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json -Depth 5), [Text.UTF8Encoding]::new($false))
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($client, $output, [IO.Compression.CompressionLevel]::Optimal, $false)
Write-Host "Клиентский архив создан: $output"
Write-Host "SHA-256 архива: $((Get-FileHash -LiteralPath $output -Algorithm SHA256).Hash)"
Write-Host 'Манифест проверяет целостность, но не подтверждает подлинность. Отпечаток сертификата следует сверить с сервером.'
