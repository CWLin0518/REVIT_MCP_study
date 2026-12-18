<#
.SYNOPSIS
  One-shot Revit add-in dev cycle: save -> close Revit -> build -> deploy -> reopen -> reconnect MCP.

.DESCRIPTION
  1. Close   If Revit is running, ask the add-in (control endpoint) to save every open document
             and exit. Workshared local files are saved locally only - never synchronized with
             central. Known-safe dialogs are clicked through UI Automation; if Revit is still
             alive after 90 seconds, stop it only if the same process confirmed all documents clean.
  2. Build   MCP-Server (npm run build) when src is newer than build; the add-in
             (dotnet build -c Release.R<yy>).
  3. Deploy  scripts/install-addon.ps1 -Version <year> -NonInteractive.
  4. Reopen  Start Revit. The add-in reads restart-session.json, starts the MCP service silently
             and reopens the same files (local files directly, original active view restored).
             The unsigned add-in prompt for RevitMCP is accepted automatically.
  5. Connect The existing revit-mcp node process reconnects by itself (every 5 s). If the
             MCP-Server build is newer than this Claude session's node process, the tool list is
             stale and only a new MCP process fixes it: the session's node is stopped and a new
             terminal is opened with `claude --resume <this session> --fork-session`, which picks
             up the task with fresh tools.

  Writes a JSON report to stdout and %APPDATA%\RevitMCP\dev-cycle-report.json.
  Exit code 0 = Revit is back with the MCP service on; non-zero = see report.error.

  Runs for several minutes: from an agent, start it in the background.

.EXAMPLE
  .\scripts\revit-dev-cycle.ps1
  .\scripts\revit-dev-cycle.ps1 -Version 2024 -SkipServerBuild
  .\scripts\revit-dev-cycle.ps1 -SpawnAgent always -ClaudeArgs '--permission-mode','acceptEdits'
#>
[CmdletBinding()]
param(
    [ValidateSet('2022', '2023', '2024', '2025', '2026', '2027')][string]$Version,
    [switch]$SkipBuild,
    [switch]$SkipServerBuild,
    [switch]$SkipDeploy,
    [switch]$NoRelaunch,
    [switch]$NoKill,
    [switch]$Force,
    [ValidateSet('auto', 'always', 'never')][string]$SpawnAgent = 'auto',
    [string]$AgentPrompt,
    [string[]]$ClaudeArgs = @(),
    [ValidateRange(1, [int]::MaxValue)][int]$CloseTimeoutSec = 90,
    [int]$StartTimeoutSec = 600
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
Import-Module (Join-Path $PSScriptRoot 'revit-automation.psm1') -Force

$repo = Split-Path -Parent $PSScriptRoot
$dir = Get-RevitMcpDir
$logPath = Join-Path $dir 'dev-cycle.log'
$reportPath = Join-Path $dir 'dev-cycle-report.json'
$manifestPath = Join-Path $dir 'restart-session.json'
$resultPath = Join-Path $dir 'restart-result.json'
$hostExe = (Get-Process -Id $PID).Path

$report = [ordered]@{
    ok = $false; startedAt = (Get-Date).ToString('s'); version = $null
    closed = $null; build = [ordered]@{}; deploy = $null; reopen = $null; mcp = $null
    dialogs = @(); steps = @(); error = $null
}

function Step([string]$msg) {
    $line = "[{0}] {1}" -f (Get-Date -Format 'HH:mm:ss'), $msg
    # Progress goes to stderr so stdout stays a single JSON document.
    [Console]::Error.WriteLine($line)
    Add-Content -Path $logPath -Value $line -Encoding UTF8
    $script:report.steps += $line
}

function Finish([int]$code) {
    # Exit 3 = Revit is back and MCP runs, but some documents did not reopen (see reopen.failed).
    if ($code -eq 0 -and $script:report.Contains('partial') -and $script:report.partial) { $code = 3 }
    $script:report.finishedAt = (Get-Date).ToString('s')
    $json = $script:report | ConvertTo-Json -Depth 10
    Set-Content -Path $reportPath -Value $json -Encoding UTF8
    $json
    exit $code
}

function Fail([string]$msg) {
    Step "FAIL: $msg"
    $script:report.error = $msg
    Finish 1
}

$seenDialogs = @{}
function Watch-Dialogs([string]$phase, [int]$procId, [switch]$ConfirmedClean) {
    # UI Automation against a process that is starting up or shutting down throws now and then.
    $found = @()
    try { $found = @(Invoke-SafeDialogRules -Phase $phase -ProcessId $procId -ConfirmedClean:$ConfirmedClean) } catch { return }
    foreach ($d in $found) {
        $key = "$($d.Action)|$($d.Title)|$($d.Text)"
        if ($d.Action -eq 'clicked') {
            Step "dialog: clicked '$($d.Button)' on '$($d.Title)' (rule $($d.Rule))"
            $script:report.dialogs += $d
        }
        elseif (-not $script:seenDialogs.ContainsKey($key)) {
            $script:seenDialogs[$key] = Get-Date
            Step "dialog: left alone '$($d.Title)' text='$($d.Text)' buttons=[$($d.Buttons)] - use scripts\revit-dialog.ps1 -Click to answer"
            $script:report.dialogs += $d
        }
    }
}

function Read-RestartResult {
    if (-not (Test-Path $resultPath)) { return $null }
    try { return Get-Content -Raw -Encoding UTF8 $resultPath | ConvertFrom-Json } catch { return $null }
}

function Invoke-Native([scriptblock]$Block) {
    # Windows PowerShell 5.1 turns any native stderr line into a terminating error under
    # $ErrorActionPreference = 'Stop' when redirected with 2>&1 (npm warnings, compiler output).
    $old = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { $out = & $Block 2>&1; return [pscustomobject]@{ Output = @($out | ForEach-Object { "$_" }); ExitCode = $LASTEXITCODE } }
    finally { $ErrorActionPreference = $old }
}

function Get-NewestWriteTime([string]$path, [string]$filter = '*') {
    if (-not (Test-Path $path)) { return [datetime]::MinValue }
    $f = Get-ChildItem -Path $path -Recurse -File -Filter $filter -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($f) { return $f.LastWriteTime } else { return [datetime]::MinValue }
}

Step "dev-cycle start (repo $repo)"

# ---------------------------------------------------------------------------
# 1. Save and close
# ---------------------------------------------------------------------------
$manifest = $null
$revit = @(Get-Process -Name Revit -ErrorAction SilentlyContinue)
if ($revit.Count -gt 1) { Fail "More than one Revit process is running ($(@($revit | ForEach-Object Id) -join ', ')). Close the extra ones first; the cycle restores exactly one." }

if ($revit.Count -eq 1) {
    $proc = $revit[0]
    $st = Invoke-RevitControl -Action status
    if (-not $st.Reachable) {
        Fail "Revit is running but its control endpoint is unreachable ($($st.Error)). Turn on the MCP service from the Revit ribbon (MCP 服務) - without it the documents cannot be saved automatically, and Revit is never closed with unsaved work."
    }
    Step "saving documents and asking Revit (pid $($proc.Id)) to exit"
    $q = @{ exit = 'true'; force = ([bool]$Force).ToString().ToLower(); timeoutSec = 300 }
    $r = Invoke-RevitControl -Action prepare-restart -Query $q -TimeoutSec 320
    if (-not $r.Reachable) { Fail "prepare-restart failed: $($r.Error)" }
    if ($r.StatusCode -ne 200) {
        $problems = @(Get-JsonProp $r.Body 'problems' @())
        Fail ("prepare-restart refused (HTTP $($r.StatusCode)): $(Get-JsonProp $r.Body 'error')" + $(if ($problems.Count) { ' | ' + ($problems -join ' | ') } else { '' }))
    }
    $manifest = Get-JsonProp $r.Body 'manifest'
    $report.closed = [ordered]@{ saved = @(Get-JsonProp $r.Body 'saved' @()); problems = @(Get-JsonProp $r.Body 'problems' @()); documents = @(Get-JsonProp $manifest 'Documents' @() | ForEach-Object { $_.PathName }) }
    Step "saved: $(@($report.closed.saved) -join ', '); waiting for Revit to exit"

    $deadline = (Get-Date).AddSeconds($CloseTimeoutSec)
    $exitState = $null
    $closeWindowSent = $false
    while (-not $proc.HasExited -and (Get-Date) -lt $deadline) {
        $exitState = Read-RestartResult
        $phaseNow = Get-JsonProp $exitState 'phase'
        $clean = (@('exiting', 'exit-stalled') -contains $phaseNow) -and [bool](Get-JsonProp $exitState 'allClean' $false)
        Watch-Dialogs 'closing' $proc.Id -ConfirmedClean:$clean
        # The add-in re-posts ExitRevit a few times; if Revit still ignores it, close the main window
        # like the user clicking X. That runs Revit's normal close flow (dialog rules still apply).
        if ($phaseNow -eq 'exit-stalled' -and $clean -and -not $closeWindowSent) {
            Step 'ExitRevit was not executed; closing the Revit main window instead'
            [void]$proc.CloseMainWindow()
            $closeWindowSent = $true
        }
        if ((Get-JsonProp $exitState 'phase') -eq 'exit-cancelled') {
            Fail "Revit cancelled the exit: $(Get-JsonProp $exitState 'reason'). Nothing was closed; rerun the cycle when the model is idle."
        }
        Start-Sleep -Seconds 2
        $proc.Refresh()
    }
    if (-not $proc.HasExited) {
        if ($NoKill) { Fail "Revit did not exit within $CloseTimeoutSec s (-NoKill set). See dialogs in the report." }
        # Stop the process only on the add-in's own check, made right before ExitRevit, that no document is modified.
        $exitState = Read-RestartResult
        if (@('exiting', 'exit-stalled') -notcontains (Get-JsonProp $exitState 'phase') -or
            (Get-JsonProp $exitState 'pid') -ne $proc.Id -or
            (Get-JsonProp $exitState 'allClean' $false) -isnot [bool] -or
            -not (Get-JsonProp $exitState 'allClean' $false)) {
            Fail "Revit did not exit within $CloseTimeoutSec s and the add-in never confirmed every document clean; refusing to stop the process. See dialogs in the report."
        }
        Step "Revit still running after $CloseTimeoutSec s; the add-in confirmed every document clean before ExitRevit, stopping the process"
        Stop-Process -InputObject $proc -Force
        if (-not $proc.WaitForExit(30000)) { Fail "Revit did not terminate. Deployment stopped." }
        $report.closed.killed = $true
    }
    Step 'Revit closed'
}
else {
    Step 'Revit is not running; nothing to save'
    # A previous cycle that stopped after closing (e.g. build error) left its manifest unconsumed.
    if (Test-Path $manifestPath) {
        try {
            $manifest = Get-Content -Raw -Encoding UTF8 $manifestPath | ConvertFrom-Json
            Step "found pending restart-session.json from $(Get-JsonProp $manifest 'CreatedUtc'); its documents will be reopened"
        } catch { $manifest = $null }
    }
}

# ---------------------------------------------------------------------------
# Version / executable
# ---------------------------------------------------------------------------
$manifestVersion = [string](Get-JsonProp $manifest 'RevitVersion')
if ($Version -and $manifestVersion -and $Version -ne $manifestVersion) {
    Fail "-Version $Version does not match the Revit that was running / is pending reopen ($manifestVersion). Building and launching different versions would leave the new code unloaded. Rerun with -Version $manifestVersion."
}
# $Version carries a ValidateSet, so it can only ever be assigned a supported year (never '').
if (-not $Version -and $manifestVersion) {
    if (@('2022', '2023', '2024', '2025', '2026', '2027') -notcontains $manifestVersion) { Fail "Unsupported Revit version in manifest: $manifestVersion" }
    $Version = $manifestVersion
}
if (-not $Version) { Fail 'Cannot tell which Revit version to build for: Revit was not running. Pass -Version.' }
$report.version = $Version
$yy = $Version.Substring(2)
$revitExe = [string](Get-JsonProp $manifest 'RevitExePath')
if (-not $revitExe -or -not (Test-Path $revitExe)) { $revitExe = "C:\Program Files\Autodesk\Revit $Version\Revit.exe" }

# ---------------------------------------------------------------------------
# 2. Build
# ---------------------------------------------------------------------------
$serverDir = Join-Path $repo 'MCP-Server'
if (-not $SkipServerBuild) {
    $srcNewest = Get-NewestWriteTime (Join-Path $serverDir 'src')
    $buildNewest = Get-NewestWriteTime (Join-Path $serverDir 'build') '*.js'
    if ($srcNewest -gt $buildNewest) {
        Step 'MCP-Server: src is newer than build, running npm run build'
        Push-Location $serverDir
        try { $nr = Invoke-Native { npm run build } } finally { Pop-Location }
        $report.build.server = [ordered]@{ ran = $true; exitCode = $nr.ExitCode }
        if ($nr.ExitCode -ne 0) { $report.build.server.tail = @($nr.Output | Select-Object -Last 30); Fail 'npm run build failed' }
    }
    else { $report.build.server = [ordered]@{ ran = $false; reason = 'build is up to date' } }
}

if (-not $SkipBuild) {
    Step "building add-in: dotnet build -c Release.R$yy"
    $csproj = Join-Path $repo 'MCP\RevitMCP.csproj'
    $nr = Invoke-Native { dotnet build -c "Release.R$yy" $csproj -nologo -v q }
    $report.build.addin = [ordered]@{ config = "Release.R$yy"; exitCode = $nr.ExitCode }
    if ($nr.ExitCode -ne 0) {
        $report.build.addin.errors = @($nr.Output | Where-Object { $_ -match 'error' } | Select-Object -First 30)
        Fail "dotnet build failed. Revit is closed; fix the build and run the cycle again (restart-session.json is kept, so the files still reopen)."
    }
}

# ---------------------------------------------------------------------------
# 2b. Decide whether this Claude session's MCP process is stale
# ---------------------------------------------------------------------------
$sessionNodes = @(Get-SessionMcpNodeProcesses)
$serverBuiltAt = Get-NewestWriteTime (Join-Path $serverDir 'build') '*.js'
$staleNodes = @($sessionNodes | Where-Object { $_.CreationDate -lt $serverBuiltAt })
$spawn = ($SpawnAgent -eq 'always') -or ($SpawnAgent -eq 'auto' -and $staleNodes.Count -gt 0)
if ($spawn -and -not $env:CLAUDE_CODE_SESSION_ID) {
    Step 'MCP tool list is stale but this is not running inside Claude Code; run /mcp -> revit-mcp -> Reconnect yourself'
    $spawn = $false
}
$report.mcp = [ordered]@{ sessionNodePids = @($sessionNodes | ForEach-Object ProcessId); stale = ($staleNodes.Count -gt 0); spawnNewSession = $spawn }


# ---------------------------------------------------------------------------
# 3. Deploy
# ---------------------------------------------------------------------------
if (-not $SkipDeploy) {
    Step "deploying to Revit $Version"
    $installer = Join-Path $PSScriptRoot 'install-addon.ps1'
    $nr = Invoke-Native { & $hostExe -NoProfile -ExecutionPolicy Bypass -File $installer -Version $Version -NonInteractive }
    $report.deploy = [ordered]@{ exitCode = $nr.ExitCode; tail = @($nr.Output | Select-Object -Last 12) }
    if ($nr.ExitCode -ne 0) { Fail 'install-addon.ps1 failed' }
}

if ($NoRelaunch) {
    Step 'NoRelaunch: leaving Revit closed'
    $report.ok = $true
    Finish 0
}

# ---------------------------------------------------------------------------
# 4. Reopen
# ---------------------------------------------------------------------------
if (-not (Test-Path $revitExe)) { Fail "Revit executable not found: $revitExe" }
if (-not (Test-Path $manifestPath)) {
    # Nothing to reopen, but the add-in still needs the manifest to start the MCP service by itself.
    $empty = [ordered]@{ CreatedUtc = (Get-Date).ToUniversalTime().ToString('o'); RevitVersion = $Version; AllSaved = $true; Documents = @() }
    Set-Content -Path $manifestPath -Value ($empty | ConvertTo-Json -Depth 4) -Encoding UTF8
}
if (Test-Path $resultPath) { Remove-Item $resultPath -Force }

Step "starting $revitExe"
$launchedAt = Get-Date
$newProc = Start-Process -FilePath $revitExe -PassThru
$deadline = $launchedAt.AddSeconds($StartTimeoutSec)
$result = $null
while ((Get-Date) -lt $deadline) {
    Start-Sleep -Seconds 3
    $newProc.Refresh()
    if ($newProc.HasExited) { Fail "Revit exited during startup (exit code $($newProc.ExitCode))." }
    Watch-Dialogs 'startup' $newProc.Id
    if (Test-Path $resultPath) {
        try { $result = Get-Content -Raw -Encoding UTF8 $resultPath | ConvertFrom-Json } catch { $result = $null }
        if ($result -and (Get-JsonProp $result 'phase') -eq 'done') { break }
    }
}
if (-not $result -or (Get-JsonProp $result 'phase') -ne 'done') {
    Fail "Revit did not finish reopening within $StartTimeoutSec s (last phase: $(Get-JsonProp $result 'phase' 'none')). Check dialogs: scripts\revit-dialog.ps1 -List"
}
$report.reopen = $result
$reopenFailed = @(Get-JsonProp $result 'failed' @())
foreach ($f in $reopenFailed) { Step "reopen failed: $($f.path) - $($f.error)" }
$report.partial = ($reopenFailed.Count -gt 0)
Step "reopened $(@(Get-JsonProp $result 'opened' @()).Count) document(s)"

$st = $null
for ($i = 0; $i -lt 20; $i++) {
    $st = Invoke-RevitControl -Action status
    if ($st.Reachable -and (Get-JsonProp $st.Body 'serviceRunning' $false)) { break }
    Start-Sleep -Seconds 1
}
if (-not $st.Reachable) { Fail "Revit is open but the MCP service is not answering: $($st.Error)" }
Step 'MCP service is running in Revit'

# ---------------------------------------------------------------------------
# 5. Reconnect
# ---------------------------------------------------------------------------
if ($spawn) {
    # Stopped only now, after Revit is back: if an earlier step had failed, this session would still
    # have its MCP. The old node may already hold the lock; its socket dies with it and the new
    # session's node takes the lock on its first connect.
    foreach ($n in $sessionNodes) {
        Step "stopping this session's revit-mcp node (pid $($n.ProcessId)) so the new session can take the connection"
        Stop-Process -Id $n.ProcessId -Force -ErrorAction SilentlyContinue
    }
    $promptPath = Join-Path $dir 'dev-cycle-resume-prompt.txt'
    $launcher = Join-Path $dir 'dev-cycle-resume.ps1'
    if (-not $AgentPrompt) {
        $AgentPrompt = "[dev-cycle 自動接手] Revit 已存檔、關閉、重新建置部署並重新開啟原檔案（報告：$reportPath）。" +
            "這是從上一個 session 分岔出來的新 session，revit-mcp 已用新的建置重新載入。" +
            "上一個 session 已停止操作 Revit。請先呼叫 get_active_view 確認連線，再接續先前未完成的任務。"
    }
    Set-Content -Path $promptPath -Value $AgentPrompt -Encoding UTF8
    $q = { param($s) "'" + ($s -replace "'", "''") + "'" }
    $extra = ($ClaudeArgs | ForEach-Object { & $q $_ }) -join ', '
    $lines = @(
        "Set-Location -LiteralPath $(& $q $repo)",
        "`$prompt = Get-Content -Raw -Encoding UTF8 -LiteralPath $(& $q $promptPath)",
        "`$extra = @($extra)",
        # A fresh session asks "New MCP server found in this project: revit-mcp" with "Continue without"
        # pre-selected (seen live), which would silently drop Revit. Enable it for this launch only.
        "`$settings = '{`"enabledMcpjsonServers`":[`"revit-mcp`"]}'",
        "& claude --resume $(& $q $env:CLAUDE_CODE_SESSION_ID) --fork-session --settings `$settings @extra `$prompt"
    )
    Set-Content -Path $launcher -Value ($lines -join "`r`n") -Encoding UTF8

    $wt = Get-Command wt.exe -ErrorAction SilentlyContinue
    if ($wt) {
        Start-Process -FilePath $wt.Source -ArgumentList @('-w', 'new', '-d', "`"$repo`"", "`"$hostExe`"", '-NoExit', '-ExecutionPolicy', 'Bypass', '-File', "`"$launcher`"")
    }
    else {
        Start-Process -FilePath $hostExe -ArgumentList @('-NoExit', '-ExecutionPolicy', 'Bypass', '-File', "`"$launcher`"") -WorkingDirectory $repo
    }
    Step 'opened a new terminal with a forked Claude session; this session should stop using Revit now'
    $report.mcp.launcher = $launcher
    $report.ok = $true
    Finish 0
}

# The existing node process reconnects on its own; confirm who got the lock.
$holder = $null
$released = $false
for ($i = 0; $i -lt 25; $i++) {
    $st = Invoke-RevitControl -Action status
    if ($st.Reachable -and (Get-JsonProp $st.Body 'locked' $false)) {
        $holder = Get-ConnectionHolder -Remote (Get-JsonProp $st.Body 'remote')
        if (-not $env:CLAUDE_PID -or ($holder -and $holder.IsSelf)) { break }
        # Release only a holder positively identified as another process; an unresolved holder
        # might be a client the user is actively using.
        if (-not $released -and $holder -and -not $holder.IsSelf) {
            Step "connection taken by another client ($(if ($holder) { $holder.Ancestry } else { 'unknown' })); releasing it once"
            Invoke-RevitControl -Action release | Out-Null
            $released = $true
        }
    }
    Start-Sleep -Seconds 2
}
$report.mcp.holder = $holder
$report.mcp.releasedForeignHolder = $released
$report.mcp.connected = [bool]($holder -and ($holder.IsSelf -or -not $env:CLAUDE_PID))
if ($sessionNodes.Count -eq 0 -and $env:CLAUDE_PID) {
    Step 'this Claude session has no revit-mcp process; run /mcp -> revit-mcp -> Reconnect'
}
elseif ($report.mcp.connected) { Step 'revit-mcp reconnected' }
else { Step 'revit-mcp has not reconnected yet; the next Revit tool call will connect (or run revit-control.ps1 -Action status)' }

$report.ok = $true
Finish 0
