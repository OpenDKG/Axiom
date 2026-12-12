# SPDX-License-Identifier: GPL-3.0-or-later
param(
    [string]$Repo = 'OpenDKG/Axiom',
    [string]$Version = 'latest',
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA 'Axiom\bin')
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$apiUrl = if ($Version -eq 'latest') {
    "https://api.github.com/repos/$Repo/releases/latest"
} else {
    $tag = if ($Version.StartsWith('v')) { $Version } else { "v$Version" }
    "https://api.github.com/repos/$Repo/releases/tags/$tag"
}

Write-Host "[Axiom CLI] Fetching release metadata from $Repo ($Version)..." -ForegroundColor Cyan
$headers = @{ 'User-Agent' = 'Axiom-CLI-Installer/2.0' }
$release = Invoke-RestMethod -Uri $apiUrl -Headers $headers
$asset = $release.assets | Where-Object { $_.name -eq 'axiom-cli-win-x64.zip' } | Select-Object -First 1
if (-not $asset) {
    throw "Release $($release.tag_name) does not contain axiom-cli-win-x64.zip."
}

$sumsAsset = $release.assets | Where-Object { $_.name -eq 'SHA256SUMS.txt' } | Select-Object -First 1
$tmpDir = Join-Path ([System.IO.Path]::GetTempPath()) ("axiom-cli-install-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $tmpDir | Out-Null

try {
    $zipPath = Join-Path $tmpDir $asset.name
    Write-Host "[Axiom CLI] Downloading $($asset.name) ($($release.tag_name))..." -ForegroundColor Cyan
    Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $zipPath -Headers $headers

    if ($sumsAsset) {
        $sumsPath = Join-Path $tmpDir 'SHA256SUMS.txt'
        Invoke-WebRequest -Uri $sumsAsset.browser_download_url -OutFile $sumsPath -Headers $headers
        $expectedLine = Get-Content $sumsPath | Where-Object { $_ -match '\s+axiom-cli-win-x64\.zip$' } | Select-Object -First 1
        if ($expectedLine) {
            $expectedHash = ($expectedLine -split '\s+')[0].Trim().ToLowerInvariant()
            $actualHash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($actualHash -ne $expectedHash) {
                throw "SHA-256 mismatch for $($asset.name): expected $expectedHash, got $actualHash"
            }
            Write-Host "[Axiom CLI] SHA-256 verified." -ForegroundColor Green
        }
    }

    New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
    Expand-Archive -Path $zipPath -DestinationPath $InstallDir -Force

    $userPath = [Environment]::GetEnvironmentVariable('Path', 'User')
    if (-not $userPath) { $userPath = '' }
    $entries = $userPath -split ';' | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
    if (-not ($entries | Where-Object { $_.TrimEnd('\') -ieq $InstallDir.TrimEnd('\') })) {
        $newPath = if ($userPath) { "$userPath;$InstallDir" } else { $InstallDir }
        [Environment]::SetEnvironmentVariable('Path', $newPath, 'User')
        $env:Path = "$env:Path;$InstallDir"
        Write-Host "[Axiom CLI] Added $InstallDir to your User PATH." -ForegroundColor Green
    }

    $exePath = Join-Path $InstallDir 'axiom.exe'
    Write-Host "[Axiom CLI] Installed to $exePath" -ForegroundColor Green
    & $exePath version
    Write-Host "Run 'axiom --help' to get started (open a new terminal if 'axiom' is not yet in PATH)." -ForegroundColor Cyan
}
finally {
    Remove-Item -Recurse -Force $tmpDir -ErrorAction SilentlyContinue
}
