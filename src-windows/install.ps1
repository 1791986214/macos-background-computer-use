# Install a local Windows 0.6.8 candidate package and its complete WorkBuddy skill.
# In a PowerShell session that permits scripts:
#   .\install.ps1 -Source .\dist\win-x64
# For manual installation, see docs/windows-installation.md.
[CmdletBinding()]
param(
    [string]$Source,
    [string]$InstallDir = (Join-Path $env:LOCALAPPDATA 'Programs\wbcu'),
    [string]$SkillDir,
    [switch]$NoSkill,
    [switch]$AddToPath,
    [switch]$SkipSmoke
)

$ErrorActionPreference = 'Stop'
$expectedVersion = '0.6.8'
$pathComparison = [StringComparison]::OrdinalIgnoreCase
$separator = [IO.Path]::DirectorySeparatorChar

function Get-FullPath([string]$Path) {
    $full = [IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path))
    if ($full -eq [IO.Path]::GetPathRoot($full)) { throw 'A filesystem root cannot be used for installation.' }
    $full.TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
}

function Test-ContainsPath([string]$Parent, [string]$Child) {
    $Child.Equals($Parent, $pathComparison) -or $Child.StartsWith($Parent + $separator, $pathComparison)
}

function Assert-NoReparsePoint([string]$Path) {
    $current = $Path
    while ($current) {
        if (Test-Path -LiteralPath $current) {
            $item = Get-Item -LiteralPath $current -Force
            if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "Refusing to follow a link: $current"
            }
        }
        $parent = Split-Path -Parent $current
        if (-not $parent -or $parent -eq $current) { break }
        $current = $parent
    }
}

function Assert-File([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw "Missing package file: $Path" }
    Assert-NoReparsePoint $Path
}

function Assert-Version([string]$Path) {
    Assert-File $Path
    $raw = & $Path version
    $code = $LASTEXITCODE
    $version = ($raw -join "`n").Trim()
    if ($code -ne 0 -or $version -cne $expectedVersion) {
        throw "Version check failed for $Path (expected $expectedVersion, exit $code)."
    }
}

function Assert-Skill([string]$Directory) {
    $metadata = Join-Path $Directory 'SKILL.md'
    Assert-File $metadata
    Assert-File (Join-Path $Directory 'references/api.md')
    Assert-File (Join-Path $Directory 'examples/quickstart.md')
    $body = Get-Content -LiteralPath $metadata -Raw -Encoding UTF8
    $frontMatter = [regex]::Match($body, '\A---\r?\n(?<body>.*?)\r?\n---(?:\r?\n|\z)', 'Singleline')
    $versions = [regex]::Matches($frontMatter.Groups['body'].Value, '(?m)^version:[ \t]*(?<v>[^\r\n]+)')
    if ($versions.Count -ne 1 -or $versions[0].Groups['v'].Value.Trim() -cne $expectedVersion) {
        throw "Skill version check failed for $Directory (expected $expectedVersion)."
    }
}

function Get-Plan([string]$Root, [string]$Destination, [string]$Group) {
    foreach ($item in Get-ChildItem -LiteralPath $Root -Recurse -Force) {
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Package contains a link: $($item.FullName)"
        }
        if ($item.PSIsContainer) { continue }
        $relative = $item.FullName.Substring($Root.Length + 1)
        $target = Join-Path $Destination $relative
        Assert-NoReparsePoint $target
        if (Test-Path -LiteralPath $target -PathType Container) {
            throw "A directory occupies the package file's destination: $target"
        }
        [pscustomobject]@{
            Source = $item.FullName
            Target = $target
            BackupPath = Join-Path $Group $relative
            Existing = (Test-Path -LiteralPath $target -PathType Leaf)
        }
    }
}

function Copy-AtomicFile([string]$From, [string]$To) {
    $parent = Split-Path -Parent $To
    Assert-NoReparsePoint $To
    New-Item -ItemType Directory -Force -Path $parent | Out-Null
    $temp = Join-Path $parent ('.wbcu-' + [Guid]::NewGuid().ToString('N') + '.tmp')
    [IO.File]::Copy($From, $temp, $false)
    try {
        if ([IO.File]::Exists($To)) { [IO.File]::Replace($temp, $To, [NullString]::Value) }
        else { [IO.File]::Move($temp, $To) }
    } finally {
        [IO.File]::Delete($temp)
    }
}

if (-not $Source) {
    $Source = $PSScriptRoot
    if (-not (Test-Path -LiteralPath (Join-Path $Source 'wbcu.exe') -PathType Leaf)) {
        $Source = Join-Path (Split-Path -Parent $PSScriptRoot) 'dist/win-x64'
    }
}
$Source = Get-FullPath $Source
$InstallDir = Get-FullPath $InstallDir
$skillSource = Join-Path $Source 'skill'
Assert-NoReparsePoint $Source
Assert-Version (Join-Path $Source 'wbcu.exe')
Assert-Version (Join-Path $Source 'wbcuf.exe')
Assert-Skill $skillSource

if ((Test-ContainsPath $Source $InstallDir) -or (Test-ContainsPath $InstallDir $Source)) {
    throw 'The package source and the installation directory must be separate.'
}

if (-not $NoSkill) {
    if (-not $SkillDir) {
        $candidates = @(
            (Join-Path $env:USERPROFILE '.workbuddy/skills/workbuddy-third-hand'),
            (Join-Path $env:APPDATA 'workbuddy/skills/workbuddy-third-hand'),
            (Join-Path $env:LOCALAPPDATA 'workbuddy/skills/workbuddy-third-hand'),
            (Join-Path $env:USERPROFILE 'Documents/WorkBuddy/skills/workbuddy-third-hand')
        )
        $SkillDir = $candidates | Where-Object { Test-Path -LiteralPath $_ -PathType Container } | Select-Object -First 1
        if (-not $SkillDir) {
            $SkillDir = $candidates | Where-Object {
                Test-Path -LiteralPath (Split-Path -Parent $_) -PathType Container
            } | Select-Object -First 1
        }
        if (-not $SkillDir) { $SkillDir = $candidates[0] }
    }
    $SkillDir = Get-FullPath $SkillDir
    if ((Test-ContainsPath $Source $SkillDir) -or (Test-ContainsPath $SkillDir $Source) -or
        (Test-ContainsPath $InstallDir $SkillDir) -or (Test-ContainsPath $SkillDir $InstallDir)) {
        throw 'Package, engine and WorkBuddy skill directories must be separate.'
    }
}

$backupParent = Join-Path (Split-Path -Parent $InstallDir) 'wbcu-install-backups'
if ((Test-ContainsPath $Source $backupParent) -or (-not $NoSkill -and
    ((Test-ContainsPath $SkillDir $backupParent) -or (Test-ContainsPath $backupParent $SkillDir)))) {
    throw 'The installation backup directory overlaps the source or skill.'
}
Assert-NoReparsePoint $backupParent
New-Item -ItemType Directory -Force -Path $backupParent | Out-Null
$lockPath = Join-Path $backupParent 'install.lock'
Assert-NoReparsePoint $lockPath
$lock = [IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', 'None')
$backupRoot = Join-Path $backupParent ([DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N').Substring(0,8))
$applied = New-Object 'System.Collections.Generic.List[object]'
$pathChanged = $false
$previousPath = $null

try {
    $plan = @(Get-Plan $Source $InstallDir 'engine')
    if (-not $NoSkill) { $plan += @(Get-Plan $skillSource $SkillDir 'skill') }

    # Save every destination original before replacing any of them.
    New-Item -ItemType Directory -Path $backupRoot | Out-Null
    foreach ($entry in $plan) {
        if ($entry.Existing) {
            $backup = Join-Path $backupRoot $entry.BackupPath
            New-Item -ItemType Directory -Force -Path (Split-Path -Parent $backup) | Out-Null
            [IO.File]::Copy($entry.Target, $backup, $false)
        }
    }
    $previousPath = [Environment]::GetEnvironmentVariable('Path', 'User')
    [pscustomobject]@{
        Version = $expectedVersion
        PreviousUserPath = $previousPath
        UserPathRequested = [bool]$AddToPath
        Files = @($plan | Select-Object Target, BackupPath, Existing)
    } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $backupRoot 'rollback.json') -Encoding UTF8

    foreach ($entry in $plan) {
        Copy-AtomicFile $entry.Source $entry.Target
        $applied.Add($entry)
    }

    $exe = Join-Path $InstallDir 'wbcu.exe'
    Assert-Version $exe
    Assert-Version (Join-Path $InstallDir 'wbcuf.exe')
    Assert-Skill (Join-Path $InstallDir 'skill')
    if (-not $NoSkill) { Assert-Skill $SkillDir }

    if (-not $SkipSmoke) {
        $raw = & $exe selftest --json
        $code = $LASTEXITCODE
        $selftest = ($raw -join "`n") | ConvertFrom-Json
        if ($code -ne 0 -or $selftest.ok -ne $true -or $selftest.failed -ne 0 -or
            $selftest.passed -lt 1 -or $selftest.version -cne $expectedVersion) {
            throw "Installed wbcu selftest failed (exit $code)."
        }
    }

    if ($AddToPath) {
        $entries = @($previousPath -split ';' | ForEach-Object { $_.Trim().TrimEnd('\', '/') })
        if ($entries -notcontains $InstallDir) {
            $nextPath = if ($previousPath) { $previousPath.TrimEnd(';') + ';' + $InstallDir } else { $InstallDir }
            [Environment]::SetEnvironmentVariable('Path', $nextPath, 'User')
            $pathChanged = $true
        }
    }

    Write-Host "Installed wbcu and wbcuf $expectedVersion at: $InstallDir"
    if (-not $NoSkill) { Write-Host "Installed complete WorkBuddy skill at: $SkillDir" }
    else { Write-Warning 'WorkBuddy skill installation was skipped by request.' }
    Write-Host "Rollback files: $backupRoot"
    Write-Host "Run: & '$exe' doctor --json"
} catch {
    $failure = $_
    if ($pathChanged) {
        try { [Environment]::SetEnvironmentVariable('Path', $previousPath, 'User') }
        catch { Write-Warning 'Could not restore user PATH. Refer to rollback.json.' }
    }
    for ($i = $applied.Count - 1; $i -ge 0; $i--) {
        $entry = $applied[$i]
        try {
            if ($entry.Existing) { Copy-AtomicFile (Join-Path $backupRoot $entry.BackupPath) $entry.Target }
            else { Remove-Item -LiteralPath $entry.Target -Force }
        } catch { Write-Warning "Could not restore: $($entry.Target)" }
    }
    Write-Warning "Install failed. Backup location: $backupRoot"
    throw $failure
} finally {
    $lock.Dispose()
}
