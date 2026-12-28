param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[a-p]{32}$')]
    [string]$ExtensionId,

    [string]$NativeHostExePath = (Join-Path $PSScriptRoot '..\chrome-native-host\FluxRoute.ChromeNativeHost.exe')
)

$ErrorActionPreference = 'Stop'

$resolvedHost = Resolve-Path -LiteralPath $NativeHostExePath -ErrorAction Stop
$hostPath = $resolvedHost.Path
$manifestPath = Join-Path $PSScriptRoot 'com.fluxroute.youtube_monitor.json'
$registryPath = 'HKCU:\Software\Google\Chrome\NativeMessagingHosts\com.fluxroute.youtube_monitor'

$manifest = [ordered]@{
    name = 'com.fluxroute.youtube_monitor'
    description = 'Локальный мост телеметрии YouTube для FluxRoute'
    path = $hostPath
    type = 'stdio'
    allowed_origins = @("chrome-extension://$ExtensionId/")
}

$json = $manifest | ConvertTo-Json -Depth 4
[System.IO.File]::WriteAllText(
    $manifestPath,
    $json,
    [System.Text.UTF8Encoding]::new($false)
)

New-Item -Path $registryPath -Force | Out-Null
Set-Item -Path $registryPath -Value $manifestPath

Write-Host 'Native Messaging Host зарегистрирован для текущего пользователя.'
Write-Host "Расширение: $ExtensionId"
Write-Host "Native host: $hostPath"
Write-Host 'Теперь перезагрузите расширение в chrome://extensions и откройте YouTube.'
