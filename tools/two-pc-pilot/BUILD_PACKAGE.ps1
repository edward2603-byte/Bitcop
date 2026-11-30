$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$uniqueBuild = [Guid]::NewGuid().ToString('N')
$target = Join-Path $repo "release\two-pc-pilot\builds\$uniqueBuild"
$server = Join-Path $target 'server'
$client = Join-Path $target 'client'
$agent = Join-Path $client 'agent'
$web = Join-Path $repo 'src\web'

foreach ($tool in @('dotnet', 'node', 'npm')) {
    if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) { throw "Не найден необходимый компонент: $tool." }
}
New-Item -ItemType Directory -Path $server, $agent -ErrorAction Stop | Out-Null
Write-Host 'Сборка веб-интерфейса...'
& npm --prefix $web ci --no-audit --no-fund
if ($LASTEXITCODE -ne 0) { throw 'Не удалось установить зависимости веб-интерфейса.' }
& npm --prefix $web run build
if ($LASTEXITCODE -ne 0) { throw 'Не удалось собрать веб-интерфейс.' }
Write-Host 'Сборка сервера...'
& dotnet publish (Join-Path $repo 'src\server\WorkControl.Api\WorkControl.Api.csproj') -c Release -o $server
if ($LASTEXITCODE -ne 0) { throw 'Не удалось собрать сервер.' }
$webRoot = Join-Path $server 'wwwroot'
New-Item -ItemType Directory -Path $webRoot -Force | Out-Null
Copy-Item -Path (Join-Path $web 'dist\*') -Destination $webRoot -Recurse
if (-not (Test-Path -LiteralPath (Join-Path $webRoot 'index.html'))) { throw 'В готовом пакете отсутствует интерфейс.' }
Write-Host 'Сборка автономного агента...'
& dotnet publish (Join-Path $repo 'src\agent\WorkControl.Agent\WorkControl.Agent.csproj') -c Release -r win-x64 --self-contained true -p:UseAppHost=true -o $agent
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath (Join-Path $agent 'WorkControl.Agent.exe'))) { throw 'Не удалось собрать автономный агент.' }
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'client\CLIENT_START.cmd') -Destination $client
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'client\CLIENT_CHECK.cmd') -Destination $client
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'client\CLIENT_CHECK.ps1') -Destination $client
Write-Host "Сборка программы готова: $target"
Write-Host 'Это только сборка. Сертификат, мастер установки и готовый клиентский ZIP ещё не подготовлены.'
