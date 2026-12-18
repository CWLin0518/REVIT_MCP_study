<#
.SYNOPSIS
  Revit MCP control-plane client: status / release / prepare-restart.

.DESCRIPTION
  Talks to the add-in's HTTP control endpoint (http://localhost:<port>/control/*), which shares
  the MCP service's listener but bypasses the exclusive WebSocket lock. Use it when an agent
  cannot reach Revit through MCP (HTTP 409 from another client, a stale session holding the
  lock) or to save-and-close Revit before deploying.

  The token comes from %APPDATA%\RevitMCP\control.token, rewritten every time the MCP service
  starts. Requests carrying an Origin header are rejected, so browsers cannot drive it.

.PARAMETER Action
  status           Service + lock state, and which local process holds the connection.
  release          Drop the current connection (same as the ribbon's Switch/Release button).
  prepare-restart  Save every open document (workshared local files: save locally, no sync),
                   write restart-session.json, then close Revit. Refuses if any document
                   cannot be saved safely unless -Force.

.PARAMETER KillHolder
  With -Action release: also stop the process holding the connection, so a stale client
  cannot win the reconnect race. Never kills a process belonging to this Claude session.

.EXAMPLE
  .\scripts\revit-control.ps1 -Action status
  .\scripts\revit-control.ps1 -Action release -KillHolder
  .\scripts\revit-control.ps1 -Action prepare-restart -NoExit
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('status', 'release', 'prepare-restart')][string]$Action,
    [switch]$KillHolder,
    [switch]$Force,
    [switch]$NoExit,
    [int]$TimeoutSec = 300
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
Import-Module (Join-Path $PSScriptRoot 'revit-automation.psm1') -Force

function Write-Result($obj, [int]$code) {
    $obj | ConvertTo-Json -Depth 8
    exit $code
}

switch ($Action) {
    'status' {
        $r = Invoke-RevitControl -Action status
        if (-not $r.Reachable) {
            $revit = @(Get-Process -Name Revit -ErrorAction SilentlyContinue)
            Write-Result ([ordered]@{
                ok = $false; reachable = $false; error = $r.Error
                revitRunning = ($revit.Count -gt 0); revitPids = @($revit | ForEach-Object Id)
                hint = $(if ($revit.Count) { 'Revit is running but the MCP service is off or not this build. Turn it on from the ribbon (MCP 服務).' } else { 'Revit is not running.' })
            }) 2
        }
        $holder = if (Get-JsonProp $r.Body 'locked' $false) { Get-ConnectionHolder -Remote (Get-JsonProp $r.Body 'remote') } else { $null }
        Write-Result ([ordered]@{ ok = $true; reachable = $true; status = $r.Body; holder = $holder }) 0
    }

    'release' {
        $before = Invoke-RevitControl -Action status
        if (-not $before.Reachable) { Write-Result ([ordered]@{ ok = $false; error = $before.Error }) 2 }
        $holder = if (Get-JsonProp $before.Body 'locked' $false) { Get-ConnectionHolder -Remote (Get-JsonProp $before.Body 'remote') } else { $null }

        $r = Invoke-RevitControl -Action release
        $killed = $null
        if ($KillHolder -and $holder) {
            if ($holder.IsSelf) {
                $killed = 'skipped: holder belongs to this Claude session'
            }
            elseif ($holder.CommandLine -notmatch 'MCP-Server') {
                $killed = "skipped: holder $($holder.Name) ($($holder.Pid)) is not a revit-mcp node process"
            }
            else {
                Stop-Process -Id $holder.Pid -Force -ErrorAction SilentlyContinue
                $killed = "stopped $($holder.Name) ($($holder.Pid))"
            }
        }
        $relOk = [bool](Get-JsonProp $r.Body 'ok' $false)
        Write-Result ([ordered]@{ ok = $relOk; released = $r.Body; previousHolder = $holder; killHolder = $killed
            note = 'Your own revit-mcp reconnects within ~5 s; call any Revit tool (e.g. get_active_view) to confirm.' }) $(if ($relOk) { 0 } else { 1 })
    }

    'prepare-restart' {
        $q = @{ exit = (-not $NoExit).ToString().ToLower(); force = ([bool]$Force).ToString().ToLower(); timeoutSec = $TimeoutSec }
        $r = Invoke-RevitControl -Action prepare-restart -Query $q -TimeoutSec ($TimeoutSec + 15)
        if (-not $r.Reachable) { Write-Result ([ordered]@{ ok = $false; error = $r.Error }) 2 }
        Write-Result ([ordered]@{ ok = ($r.StatusCode -eq 200); httpStatus = $r.StatusCode; result = $r.Body }) $(if ($r.StatusCode -eq 200) { 0 } else { 1 })
    }
}
