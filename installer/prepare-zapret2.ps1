<#
    Bundle the official Bol-Van Zapret2 Windows engine for FluxRoute.

    The archive is pinned by commit, byte size and SHA-256. Only the Zapret2
    executable, its Cygwin/WinDivert runtime, Lua modules and bundled data
    are copied. The legacy winws.exe and service scripts are intentionally
    excluded: the existing engine/ folder remains the separate Flowseal/Zapret1
    installation and user-owned data.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$PublishDir,

    [string]$PinFile
)

$ErrorActionPreference = 'Stop'
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
if ([string]::IsNullOrWhiteSpace($PinFile)) {
    $PinFile = Join-Path $scriptDir 'zapret2-bundle-pin.json'
}

if (-not (Test-Path -LiteralPath $PinFile -PathType Leaf)) {
    throw "Zapret2 bundle pin file not found: $PinFile"
}
if (-not (Test-Path -LiteralPath $PublishDir -PathType Container)) {
    throw "Publish directory does not exist: $PublishDir"
}

$pin = Get-Content -LiteralPath $PinFile -Raw | ConvertFrom-Json
if ($pin.repository -cne 'bol-van/zapret-win-bundle'
    -or $pin.commit -notmatch '^[0-9a-f]{40}$'
    -or $pin.archiveSha256 -notmatch '^[0-9a-f]{64}$'
    -or [string]::IsNullOrWhiteSpace([string]$pin.archiveUrl)
    -or [string]::IsNullOrWhiteSpace([string]$pin.sourceDirectory)) {
    throw "Invalid Zapret2 bundle pin file: $PinFile"
}

$expectedUrl = "https://codeload.github.com/bol-van/zapret-win-bundle/zip/$($pin.commit)"
if ($pin.archiveUrl -cne $expectedUrl) {
    throw "Pinned archive URL does not match the repository and commit: $($pin.archiveUrl)"
}

$publishPath = (Resolve-Path -LiteralPath $PublishDir).Path
$tempRoot = Join-Path ([IO.Path]::GetTempPath()) ('fluxroute-zapret2-' + [guid]::NewGuid().ToString('N'))
$zipPath = Join-Path $tempRoot 'zapret2-bundle.zip'
$extractPath = Join-Path $tempRoot 'extract'
$enginePath = Join-Path $publishPath 'engine2'

try {
    New-Item -ItemType Directory -Path $tempRoot, $extractPath -Force | Out-Null
    Write-Host "Downloading pinned Zapret2 Windows bundle commit $($pin.commit)..."
    Invoke-WebRequest -Uri $pin.archiveUrl -OutFile $zipPath -UseBasicParsing

    $actualBytes = (Get-Item -LiteralPath $zipPath).Length
    if ([int64]$pin.archiveSizeBytes -ne $actualBytes) {
        throw "Zapret2 archive size mismatch: expected $($pin.archiveSizeBytes), got $actualBytes."
    }

    $actualHash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $expectedHash = ([string]$pin.archiveSha256).ToLowerInvariant()
    if ($actualHash -cne $expectedHash) {
        throw "Zapret2 archive SHA-256 mismatch: expected $expectedHash, got $actualHash."
    }
    Write-Host "Pinned Zapret2 archive SHA-256 confirmed: $actualHash"

    Expand-Archive -LiteralPath $zipPath -DestinationPath $extractPath -Force
    $sourceCandidates = Get-ChildItem -LiteralPath $extractPath -Directory -Force |
        ForEach-Object { Join-Path $_.FullName $pin.sourceDirectory } |
        Where-Object { Test-Path -LiteralPath $_ -PathType Container }
    $sourceEngine = $sourceCandidates | Select-Object -First 1
    if (-not $sourceEngine) {
        throw "The pinned archive does not contain $($pin.sourceDirectory)."
    }

    $requiredFiles = @(
        'winws2.exe',
        'cygwin1.dll',
        'WinDivert.dll',
        'WinDivert64.sys',
        'lua\zapret-lib.lua',
        'lua\zapret-antidpi.lua'
    )
    foreach ($relativePath in $requiredFiles) {
        $path = Join-Path $sourceEngine $relativePath
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
            throw "Required Zapret2 runtime file is missing from the pinned bundle: $relativePath"
        }
    }

    if (Test-Path -LiteralPath $enginePath) {
        Remove-Item -LiteralPath $enginePath -Recurse -Force
    }
    New-Item -ItemType Directory -Path $enginePath -Force | Out-Null

    foreach ($name in @('winws2.exe', 'cygwin1.dll', 'WinDivert.dll', 'WinDivert64.sys')) {
        Copy-Item -LiteralPath (Join-Path $sourceEngine $name) -Destination $enginePath -Force
    }
    foreach ($directory in @('lua', 'files')) {
        $sourceDirectory = Join-Path $sourceEngine $directory
        if (Test-Path -LiteralPath $sourceDirectory -PathType Container) {
            Copy-Item -Path $sourceDirectory -Destination $enginePath -Recurse -Force
        }
    }

    $pinRecord = @(
        "repository=$($pin.repository)",
        "commit=$($pin.commit)",
        "commit_date=$($pin.commitDate)",
        "archive_sha256=$actualHash",
        "archive_size_bytes=$actualBytes",
        "source_url=$($pin.archiveUrl)"
    ) -join "`r`n"
    [IO.File]::WriteAllText(
        (Join-Path $enginePath 'zapret2-bundle-pin.txt'),
        $pinRecord + "`r`n",
        [Text.UTF8Encoding]::new($false)
    )

    $noticesPath = Join-Path $publishPath 'Resources\Zapret2\THIRD_PARTY_NOTICES.md'
    if (-not (Test-Path -LiteralPath $noticesPath -PathType Leaf)) {
        throw "Zapret2 third-party notices were not copied into publish output: $noticesPath"
    }

    Write-Host "Bundled winws2.exe and matching Lua/WinDivert runtime into $enginePath"
}
finally {
    if (Test-Path -LiteralPath $tempRoot) {
        Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
