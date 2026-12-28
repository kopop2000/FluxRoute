$ErrorActionPreference = 'Stop'

$registryPath = 'HKCU:\Software\Google\Chrome\NativeMessagingHosts\com.fluxroute.youtube_monitor'
$manifestPath = Join-Path $PSScriptRoot 'com.fluxroute.youtube_monitor.json'

if (Test-Path -LiteralPath $registryPath) {
    Remove-Item -LiteralPath $registryPath -Force
}

if (Test-Path -LiteralPath $manifestPath) {
    Remove-Item -LiteralPath $manifestPath -Force
}

Write-Host 'Регистрация FluxRoute YouTube Monitor удалена.'
