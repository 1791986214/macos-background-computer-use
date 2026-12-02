# Retrieve and verify the historical Windows Release archive.
# Use the current local candidate archive for 0.6.8 installation.
[CmdletBinding()]
param(
    [string]$Url = 'https://github.com/1791986214/macos-background-computer-use/releases/download/v0.6.6-rc1/wbcu-windows-win-x64-0.6.6.zip',
    [string]$Dest = (Join-Path $env:TEMP 'wbcu-setup'),
    [string]$Sha256
)

$ErrorActionPreference = 'Stop'
$legacyUrl = 'https://github.com/1791986214/macos-background-computer-use/releases/download/v0.6.6-rc1/wbcu-windows-win-x64-0.6.6.zip'
$legacyHash = '508f9f2d4ba6cd767cd1d93ecd499dd30be9222ffb649f2f0a6cc9f7722d7acd'
if ($Url -ceq $legacyUrl) {
    if ($Sha256 -and $Sha256 -ne $legacyHash) { throw 'The historical asset has a pinned SHA256.' }
    $Sha256 = $legacyHash
}
if ($Sha256 -notmatch '\A[0-9a-fA-F]{64}\z') { throw 'Provide a trusted SHA256 for a custom archive URL.' }

$stage = Join-Path $Dest ([Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $stage -Force | Out-Null
$zip = Join-Path $stage 'wbcu.zip'
$package = Join-Path $stage 'package'

Invoke-WebRequest -Uri $Url -OutFile $zip -UseBasicParsing
$actual = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash
if ($actual -ne $Sha256) { throw 'SHA256 mismatch. The download was not extracted.' }
Expand-Archive -LiteralPath $zip -DestinationPath $package
if (-not (Test-Path -LiteralPath (Join-Path $package 'wbcu.exe') -PathType Leaf)) {
    throw 'The archive does not contain wbcu.exe at the package root.'
}
if ($Url -ceq $legacyUrl) { Write-Host 'Verified historical v0.6.6-rc1 archive (engine 0.6.5).' }
Write-Host "Package extracted to: $package"
Write-Host 'The installed engine and skill were not changed. For local 0.6.8 installation, see docs/windows-installation.md.'
