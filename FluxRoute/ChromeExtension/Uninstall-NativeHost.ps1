$ErrorActionPreference = 'Stop'

$registryPath = 'HKCU:\Software\Google\Chrome\NativeMessagingHosts\com.fluxroute.youtube_monitor'
$manifestDirectory = Join-Path $env:LOCALAPPDATA 'FluxRoute\ChromeNativeHost'
$manifestPath = Join-Path $manifestDirectory 'com.fluxroute.youtube_monitor.json'

if (Test-Path -LiteralPath $registryPath) {
    Remove-Item -LiteralPath $registryPath -Force
}

if (Test-Path -LiteralPath $manifestPath) {
    Remove-Item -LiteralPath $manifestPath -Force
}

if (Test-Path -LiteralPath $manifestDirectory) {
    $remainingFiles = Get-ChildItem -LiteralPath $manifestDirectory -Force
    if ($remainingFiles.Count -eq 0) {
        Remove-Item -LiteralPath $manifestDirectory -Force
    }
}

Write-Host 'Регистрация FluxRoute YouTube Monitor удалена.'
