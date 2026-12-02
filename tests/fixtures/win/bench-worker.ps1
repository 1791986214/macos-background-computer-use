<#
Runs against an already-open disposable Windows capture fixture, preferably one
whose pixels change continuously. It issues no activation, input or UI mutations.

  powershell -NoProfile -File .\tests\fixtures\win\bench-worker.ps1 `
    -Engine C:\candidate\wbcu.exe -Fast C:\candidate\wbcuf.exe -SessionId s...
  Replace -SessionId with -Hwnd 0x... when a fixture does not have a session.
  -IncludeColdCapture adds 100+ standalone engine captures without the Worker.

All pipe faults and shutdown operate on a disposable Worker with a random pipe
name. PNGs are written only under a private temporary directory.
#>
[CmdletBinding(DefaultParameterSetName='Session')]
param(
    [Parameter(Mandatory=$true)] [string] $Engine,
    [Parameter(Mandatory=$true)] [string] $Fast,
    [Parameter(Mandatory=$true, ParameterSetName='Session')] [string] $SessionId,
    [Parameter(Mandatory=$true, ParameterSetName='Window')] [string] $Hwnd,
    [ValidateRange(100,10000)] [int] $Samples = 100,
    [switch] $IncludeColdCapture
)

$ErrorActionPreference = 'Stop'
$Engine = (Resolve-Path -LiteralPath $Engine).Path
$Fast = (Resolve-Path -LiteralPath $Fast).Path
$targetArgs = if ($SessionId) { @('--id', $SessionId) } else { @('--hwnd', $Hwnd) }
$pipeName = 'wbcu-worker-bench-' + [Guid]::NewGuid().ToString('N')
$root = Join-Path ([IO.Path]::GetTempPath()) $pipeName
$shot = Join-Path $root 'sample.png'
$previousPipe = $env:WBCU_WORKER_PIPE
$env:WBCU_WORKER_PIPE = $pipeName
$worker = $null

function Invoke-Candidate([string] $Exe, [string[]] $ArgsList) {
    $info = New-Object Diagnostics.ProcessStartInfo
    $info.FileName = $Exe
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    if ($null -ne $info.PSObject.Properties['ArgumentList']) {
        foreach ($argument in $ArgsList) { $info.ArgumentList.Add($argument) }
    } else {
        # PS 5.1 runs on .NET Framework, which has only the command-line string.
        $quoted = foreach ($argument in $ArgsList) {
            if ($argument.Contains('"')) { throw 'Benchmark arguments must not contain quotes' }
            '"' + ($argument -replace '(\\+)$', '$1$1') + '"'
        }
        $info.Arguments = $quoted -join ' '
    }
    $process = [Diagnostics.Process]::Start($info)
    try {
        $out = $process.StandardOutput.ReadToEndAsync()
        $err = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit(12000)) {
            $process.Kill()
            throw "Candidate timed out: $Exe $($ArgsList[0])"
        }
        if (-not $out.Wait(2000) -or -not $err.Wait(2000)) { throw "Candidate streams stayed open: $Exe" }
        $code = $process.ExitCode
        $message = $out.Result
        if (-not $message) { throw "No JSON from $Exe (exit ${code}): $($err.Result)" }
        return @{ Code = $code; Json = ConvertFrom-Json $message }
    }
    finally {
        $process.Dispose()
    }
}

function Assert-Success($Reply, [string] $Label) {
    if ($Reply.Code -ne 0 -or -not $Reply.Json.ok) {
        throw "$Label failed $($Reply.Code) $($Reply.Json | ConvertTo-Json -Compress -Depth 7)"
    }
}

function Open-Pipe {
    $options = [IO.Pipes.PipeOptions]::Asynchronous
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', $pipeName, [IO.Pipes.PipeDirection]::InOut, $options)
    try {
        $pipe.Connect(1000)
        return $pipe
    }
    catch {
        $pipe.Dispose()
        throw
    }
}

function Send-Private($Payload) {
    $client = Open-Pipe
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes(($Payload | ConvertTo-Json -Compress) + "`n")
        $client.Write($bytes, 0, $bytes.Length)
        $client.Flush()
        $reader = [IO.StreamReader]::new($client)
        $read = $reader.ReadLineAsync()
        if (-not $read.Wait(5000) -or -not $read.Result) { throw "Private worker did not reply" }
        return $read.Result | ConvertFrom-Json
    }
    finally {
        $client.Dispose()
    }
}

function Assert-PeerClosed($Client, [string] $Label) {
    $reader = [IO.StreamReader]::new($Client)
    $read = $reader.ReadLineAsync()
    try {
        if (-not $read.Wait(4000) -or $null -ne $read.Result) { throw "$Label did not close" }
    }
    catch {
        if ($_.Exception.GetBaseException() -isnot [IO.IOException]) { throw }
    }
}

function Write-Result([string] $Layer, $Data) {
    [pscustomobject]@{ layer = $Layer; data = $Data } | ConvertTo-Json -Compress -Depth 8
}

function Percentile($Sorted, [double] $P) {
    return [Math]::Round($Sorted[[Math]::Ceiling($Sorted.Count * $P) - 1], 2)
}

function Measure-Processes([string] $Label, [string] $Exe, [string[]] $ArgsList, [switch] $Capture) {
    $times = New-Object Collections.Generic.List[double]
    $methods = @{}
    $stale = 0
    $fallback = 0
    $errors = @{}
    for ($i = 0; $i -lt $Samples; $i++) {
        $watch = [Diagnostics.Stopwatch]::StartNew()
        $reply = Invoke-Candidate $Exe $ArgsList
        $watch.Stop()
        $times.Add($watch.Elapsed.TotalMilliseconds)
        if ($reply.Code -ne 0 -or -not $reply.Json.ok) {
            $key = if ($reply.Json.errorCode) { [string]$reply.Json.errorCode } else { 'exit_' + $reply.Code }
            $errors[$key] = 1 + [int]$errors[$key]
            continue
        }
        if ($Capture) {
            $data = $reply.Json.data
            if (-not $data.targetHwnd -or $data.targetPid -le 0 -or $data.dpi -le 0) {
                throw "Missing capture identity fields in $Label"
            }
            if ($data.isStale) { $stale++ }
            if ($data.worker -eq $false -or ($Label -eq 'engine-process-worker-png' -and $data.worker -ne $true)) {
                $fallback++
            }
            $methods[[string]$reply.Json.method] = 1 + [int]$methods[[string]$reply.Json.method]
        }
    }
    $sorted = @($times | Sort-Object)
    Write-Result $Label @{
        samples = $Samples; p50 = Percentile $sorted 0.50; p95 = Percentile $sorted 0.95
        p99 = Percentile $sorted 0.99; max = [Math]::Round($sorted[-1], 2)
        failures = $errors; captureMethods = $methods; stale = $stale; localFallbacks = $fallback
    }
    if ($errors.Count -gt 0) { throw "$Label reported failed samples" }
    if ($Capture) {
        if (-not (Test-Path -LiteralPath $shot -PathType Leaf)) { throw "$Label did not create PNG" }
        $file = [IO.File]::OpenRead($shot)
        try {
            $header = New-Object byte[] 8
            if ($file.Read($header, 0, 8) -ne 8 -or [Convert]::ToBase64String($header) -ne 'iVBORw0KGgo=') {
                throw "$Label did not create a valid PNG header"
            }
        } finally { $file.Dispose() }
    }
}

try {
    [IO.Directory]::CreateDirectory($root) | Out-Null
    $worker = Start-Process -PassThru -FilePath $Engine -ArgumentList @('__worker', '--pipe', $pipeName) -WindowStyle Hidden
    $limit = [Diagnostics.Stopwatch]::StartNew()
    $ping = $null
    while ($limit.Elapsed.TotalSeconds -lt 10) {
        $ping = Invoke-Candidate $Fast @('ping')
        if ($ping.Code -eq 0) { break }
        if ($worker.HasExited) { throw "Private Worker exited with code $($worker.ExitCode)" }
        Start-Sleep -Milliseconds 80
    }
    Assert-Success $ping 'startup ping'
    if ($ping.Json.data.pid -ne $worker.Id) { throw 'Private pipe returned an unexpected worker PID' }

    $duplicate = Start-Process -PassThru -FilePath $Engine -ArgumentList @('__worker', '--pipe', $pipeName) -WindowStyle Hidden
    try {
        if (-not $duplicate.WaitForExit(5000) -or $duplicate.ExitCode -ne 0) { throw 'A second Worker did not exit cleanly' }
    } finally {
        if (-not $duplicate.HasExited) { $duplicate.Kill() }
        $duplicate.Dispose()
    }

    $partial = Open-Pipe
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes('{"op":"cap')
        $partial.Write($bytes, 0, $bytes.Length)
        Assert-Success (Invoke-Candidate $Fast @('ping')) 'ping during an incomplete request'
        Assert-PeerClosed $partial 'Incomplete request deadline'
    } finally {
        $partial.Dispose()
    }
    $disconnected = Open-Pipe
    $disconnected.Dispose()
    $oversized = Open-Pipe
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes(('x' * 66000) + "`n")
        try {
            $oversized.Write($bytes, 0, $bytes.Length)
            Assert-PeerClosed $oversized 'Oversized frame'
        } catch [IO.IOException] {}
    } finally {
        $oversized.Dispose()
    }
    $unknown = Send-Private @{ op = 'unknown-benchmark-op' }
    if ($unknown.ok -or $unknown.errorCode -ne 'bad_op') { throw 'Unsupported RPC was accepted' }
    $alive = Invoke-Candidate $Fast @('status')
    Assert-Success $alive 'status after peer faults'
    if ($alive.Json.data.pid -ne $worker.Id) { throw 'Private Worker was replaced during fault tests' }
    Write-Result 'faults' @{
        singleton = $true; partialDeadline = $true; concurrentPing = $true; oversizedDisconnected = $true
        survivedDisconnect = $true; rejectedUnsupportedOp = $true; workerPid = $worker.Id; workerVersion = $ping.Json.data.version
    }

    $warm = Invoke-Candidate $Fast (@('capture') + $targetArgs + @('--out', $shot))
    Assert-Success $warm 'fixture warm capture'
    $wrongOwner = Send-Private @{ op = 'capture'; hwnd = $warm.Json.data.targetHwnd; expectedPid = 2147483647 }
    if ($wrongOwner.ok -or $wrongOwner.errorCode -ne 'target_mismatch') { throw 'Wrong target PID was accepted' }
    $badOutputPath = Join-Path $root 'directory-at-output-path'
    [IO.Directory]::CreateDirectory($badOutputPath) | Out-Null
    $badOutput = Send-Private @{ op = 'capture'; hwnd = $warm.Json.data.targetHwnd; out = $badOutputPath }
    if ($badOutput.ok -or $badOutput.errorCode -ne 'worker_output_failed') { throw 'PNG write failure was accepted' }
    Write-Result 'capture-integrity' @{
        targetHwnd = $warm.Json.data.targetHwnd; targetPid = $warm.Json.data.targetPid; dpi = $warm.Json.data.dpi
        rejectedWrongPid = $true; reportedOutputFailure = $true
    }

    foreach ($connection in @('reuse', 'reconnect')) {
        $reply = Invoke-Candidate $Fast @('bench','--n',"$Samples",'--op','ping','--connection',$connection)
        Assert-Success $reply "in-process ping ($connection)"
        Write-Result "ipc-ping-$connection" $reply.Json.data
    }
    $reply = Invoke-Candidate $Fast (@('bench','--n',"$Samples",'--op','capture','--connection','reuse') + $targetArgs)
    Assert-Success $reply 'in-process capture (reuse)'
    Write-Result 'worker-capture-metadata' $reply.Json.data

    Measure-Processes 'fast-process-ping' $Fast @('ping')
    Remove-Item -LiteralPath $shot
    Measure-Processes 'fast-process-worker-png' $Fast (@('capture') + $targetArgs + @('--out', $shot)) -Capture
    Remove-Item -LiteralPath $shot
    Measure-Processes 'engine-process-worker-png' $Engine (@('capture') + $targetArgs + @('--out', $shot, '--json')) -Capture
    if ($IncludeColdCapture) {
        Remove-Item -LiteralPath $shot
        Measure-Processes 'engine-process-no-worker-png' $Engine (@('capture') + $targetArgs + @('--out', $shot, '--json','--no-worker')) -Capture
    }
}
finally {
    if ($worker) {
        try {
            if (-not $worker.HasExited) {
                try {
                    $status = Send-Private @{ op = 'status' }
                    if ($status.data.pid -eq $worker.Id) { Send-Private @{ op = 'shutdown' } | Out-Null }
                } catch { Write-Warning "Private Worker did not respond to shutdown: $_" }
                if (-not $worker.WaitForExit(2500)) { $worker.Kill(); $worker.WaitForExit() }
            }
        } finally { $worker.Dispose() }
    }
    $env:WBCU_WORKER_PIPE = $previousPipe
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Force -Recurse }
}
