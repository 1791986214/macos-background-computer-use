# Build and stage a Windows package with .NET SDK 8+.
# In a PowerShell session that permits scripts:
#   .\src-windows\build.ps1
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [ValidateSet('win-x64', 'win-arm64')]
    [string]$Runtime = 'win-x64',
    [switch]$SkipTests,
    [switch]$SelfContained
)

$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$repo = Split-Path -Parent $here
$distribution = Join-Path $repo 'dist'
$out = Join-Path $distribution $Runtime
$token = [Guid]::NewGuid().ToString('N')
$stage = Join-Path $distribution (".$Runtime-$token")
$previous = Join-Path $distribution ("$Runtime-previous-$token")
$runtimeMode = ([bool]$SelfContained).ToString().ToLowerInvariant()

function Invoke-Dotnet([string[]]$Arguments) {
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($Arguments[0]) failed (exit $LASTEXITCODE)." }
}

function Publish-Project([string]$Project, [string]$Output) {
    Invoke-Dotnet @('publish', (Join-Path $here $Project), '-c', $Configuration,
        '-r', $Runtime, '--self-contained', $runtimeMode, '-o', $Output, '--nologo')
}

Invoke-Dotnet @('--version')
Invoke-Dotnet @('build', (Join-Path $here 'Wbcu.sln'), '-c', $Configuration, '--nologo')
if (-not $SkipTests) {
    Invoke-Dotnet @('test', (Join-Path $here 'Wbcu.Tests/Wbcu.Tests.csproj'), '-c', $Configuration, '--nologo')
}

try {
    New-Item -ItemType Directory -Force -Path $stage | Out-Null
    Publish-Project 'Wbcu.Windows/Wbcu.Windows.csproj' $stage
    Publish-Project 'Wbcu.Fast/Wbcu.Fast.csproj' $stage
    $testapps = Join-Path $stage 'testapps'
    Publish-Project 'Wbcu.TestApp.Win32/Wbcu.TestApp.Win32.csproj' $testapps
    Publish-Project 'Wbcu.TestApp/Wbcu.TestApp.csproj' $testapps
    Publish-Project 'Wbcu.GuiTests/Wbcu.GuiTests.csproj' $testapps

    Copy-Item -LiteralPath (Join-Path $repo 'skills/workbuddy-third-hand') -Destination (Join-Path $stage 'skill') -Recurse
    Copy-Item -LiteralPath (Join-Path $repo 'tests/integration/upstream-real-package.cjs') -Destination $testapps
    Copy-Item -LiteralPath (Join-Path $repo 'tests/fixtures/win/bench-worker.ps1') -Destination $testapps
    foreach ($script in 'install.ps1', 'uninstall.ps1', 'install-windows.ps1') {
        Copy-Item -LiteralPath (Join-Path $here $script) -Destination $stage
    }
    foreach ($required in 'wbcu.exe', 'wbcuf.exe', 'skill/SKILL.md', 'skill/references/api.md', 'skill/examples/quickstart.md') {
        if (-not (Test-Path -LiteralPath (Join-Path $stage $required) -PathType Leaf)) {
            throw "Build package is missing: $required"
        }
    }

    if (Test-Path -LiteralPath $out) { Move-Item -LiteralPath $out -Destination $previous }
    try { Move-Item -LiteralPath $stage -Destination $out }
    catch {
        if (Test-Path -LiteralPath $previous) { Move-Item -LiteralPath $previous -Destination $out }
        throw
    }
    Write-Host "Package staged: $out"
    if (Test-Path -LiteralPath $previous) { Write-Host "Previous build preserved: $previous" }
} finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
}
