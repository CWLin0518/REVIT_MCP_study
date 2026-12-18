# ============================================================================
# revit-automation.psm1 — shared helpers for the Revit dev cycle
# ============================================================================
# Used by:
#   scripts/revit-control.ps1    control-plane client (status / release / prepare-restart)
#   scripts/revit-dialog.ps1     list / click Revit dialogs through UI Automation
#   scripts/revit-dev-cycle.ps1  save -> close -> build -> deploy -> reopen -> reconnect
#
# The control plane is the add-in's HTTP endpoint at http://localhost:<port>/control/*
# (MCP/Core/ControlEndpoint.cs). It is NOT the MCP WebSocket and runs no model commands;
# it exists so an agent can recover when the MCP connection itself is unusable.
# ============================================================================

Set-StrictMode -Version Latest

function Get-RevitMcpDir {
    $dir = Join-Path $env:APPDATA 'RevitMCP'
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
    return $dir
}

function Get-RevitMcpPort {
    if ($env:REVIT_MCP_PORT -match '^\d+$') { return [int]$env:REVIT_MCP_PORT }
    $cfg = Join-Path (Get-RevitMcpDir) 'config.json'
    if (Test-Path $cfg) {
        try {
            $json = Get-Content -Raw -Encoding UTF8 $cfg | ConvertFrom-Json
            if ($json.PSObject.Properties.Name -contains 'Port' -and [int]$json.Port -gt 0) { return [int]$json.Port }
        } catch { }
    }
    return 8964
}

function Invoke-RevitControl {
    <#
      Calls the add-in control endpoint. Returns a pscustomobject with
      Reachable / StatusCode / Body (parsed JSON or $null) / Error.
    #>
    param(
        [Parameter(Mandatory)][ValidateSet('status', 'release', 'prepare-restart')][string]$Action,
        [hashtable]$Query = @{},
        [int]$TimeoutSec = 15
    )
    $tokenPath = Join-Path (Get-RevitMcpDir) 'control.token'
    if (-not (Test-Path $tokenPath)) {
        return [pscustomobject]@{ Reachable = $false; StatusCode = 0; Body = $null; Error = "control.token not found ($tokenPath). Is the MCP service running in Revit?" }
    }
    $token = (Get-Content -Raw -Encoding UTF8 $tokenPath).Trim()
    $port = Get-RevitMcpPort
    $qs = ($Query.GetEnumerator() | ForEach-Object { "$($_.Key)=$([uri]::EscapeDataString([string]$_.Value))" }) -join '&'
    $uri = "http://localhost:$port/control/$Action" + $(if ($qs) { "?$qs" } else { '' })
    $method = if ($Action -eq 'status') { 'GET' } else { 'POST' }

    try {
        $req = [System.Net.HttpWebRequest]::Create($uri)
        $req.Method = $method
        $req.Timeout = $TimeoutSec * 1000
        $req.ReadWriteTimeout = $TimeoutSec * 1000
        $req.Headers.Add('X-RevitMCP-Control-Token', $token)
        if ($method -eq 'POST') { $req.ContentLength = 0 }
        $resp = $null
        try { $resp = $req.GetResponse() }
        catch [System.Net.WebException] {
            if ($_.Exception.Response) { $resp = $_.Exception.Response } else { throw }
        }
        $code = [int]$resp.StatusCode
        $reader = New-Object System.IO.StreamReader($resp.GetResponseStream(), [System.Text.Encoding]::UTF8)
        $text = $reader.ReadToEnd()
        $reader.Close(); $resp.Close()
        $body = $null
        try { $body = $text | ConvertFrom-Json } catch { }
        return [pscustomobject]@{ Reachable = $true; StatusCode = $code; Body = $body; Error = $(if ($body -and $body.PSObject.Properties.Name -contains 'error') { $body.error } else { $null }) }
    }
    catch {
        return [pscustomobject]@{ Reachable = $false; StatusCode = 0; Body = $null; Error = $_.Exception.Message }
    }
}

function Get-JsonProp {
    <# StrictMode-safe property read on ConvertFrom-Json output. #>
    param($Object, [string]$Name, $Default = $null)
    if ($null -eq $Object) { return $Default }
    if ($Object.PSObject.Properties.Name -contains $Name) { return $Object.$Name }
    return $Default
}

function Get-ProcessAncestry {
    param([int]$ProcessId)
    $chain = @()
    $p = $ProcessId
    for ($i = 0; $i -lt 12 -and $p -gt 0; $i++) {
        $w = Get-CimInstance Win32_Process -Filter "ProcessId=$p" -ErrorAction SilentlyContinue
        if (-not $w) { break }
        $chain += $w
        $p = [int]$w.ParentProcessId
    }
    return $chain
}

function Get-ConnectionHolder {
    <#
      Maps the add-in's reported remote endpoint (e.g. 127.0.0.1:54321) to the local
      process that owns that client socket, and says whether it belongs to the Claude
      session running this script ($env:CLAUDE_PID).
    #>
    param([string]$Remote)
    if ([string]::IsNullOrWhiteSpace($Remote)) { return $null }
    if ($Remote -notmatch ':(\d+)$') { return $null }
    $clientPort = [int]$Matches[1]
    $owner = $null
    try {
        $conn = Get-NetTCPConnection -LocalPort $clientPort -ErrorAction Stop | Where-Object { $_.RemotePort -eq (Get-RevitMcpPort) } | Select-Object -First 1
        if ($conn) { $owner = [int]$conn.OwningProcess }
    } catch {
        $line = netstat -ano | Select-String -Pattern ":$clientPort\s+\S+:$(Get-RevitMcpPort)\s+ESTABLISHED\s+(\d+)" | Select-Object -First 1
        if ($line) { $owner = [int]$line.Matches[0].Groups[1].Value }
    }
    if (-not $owner) { return $null }
    $chain = @(Get-ProcessAncestry -ProcessId $owner)
    $isSelf = $false
    if ($env:CLAUDE_PID -match '^\d+$') { $isSelf = @($chain | Where-Object { $_.ProcessId -eq [int]$env:CLAUDE_PID }).Count -gt 0 }
    return [pscustomobject]@{
        Pid         = $owner
        Name        = $(if ($chain.Count) { $chain[0].Name } else { '?' })
        CommandLine = $(if ($chain.Count) { $chain[0].CommandLine } else { $null })
        Ancestry    = ($chain | ForEach-Object { "$($_.Name)($($_.ProcessId))" }) -join ' <- '
        IsSelf      = $isSelf
    }
}

function Get-SessionMcpNodeProcesses {
    <# revit-mcp node processes started by the Claude session running this script. #>
    if ($env:CLAUDE_PID -notmatch '^\d+$') { return @() }
    $claudePid = [int]$env:CLAUDE_PID
    $all = @(Get-CimInstance Win32_Process -Filter "Name='node.exe'" -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -match 'MCP-Server[\\/]+build[\\/]+index\.js' })
    return @($all | Where-Object {
        @(Get-ProcessAncestry -ProcessId $_.ProcessId | Where-Object { $_.ProcessId -eq $claudePid }).Count -gt 0
    })
}

# ----------------------------------------------------------------------------
# UI Automation: Revit dialogs
# ----------------------------------------------------------------------------

function Initialize-Uia {
    Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes -ErrorAction Stop
}

function Get-RevitDialogs {
    <#
      Returns every top-level window of the Revit process(es) except the main frame,
      plus windows directly under the main frame (owned modal dialogs), with their
      title, text and buttons.
    #>
    param([int[]]$ProcessId)
    Initialize-Uia
    $AE = [System.Windows.Automation.AutomationElement]
    $TS = [System.Windows.Automation.TreeScope]
    $CT = [System.Windows.Automation.ControlType]
    if (-not $ProcessId) { $ProcessId = @(Get-Process -Name Revit -ErrorAction SilentlyContinue | ForEach-Object Id) }
    $result = @()
    foreach ($procId in $ProcessId) {
        $mainHandle = 0
        try { $mainHandle = [int64](Get-Process -Id $procId -ErrorAction Stop).MainWindowHandle } catch { continue }
        $pidCond = New-Object System.Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $procId)
        $tops = @($AE::RootElement.FindAll($TS::Children, $pidCond))
        $windows = New-Object System.Collections.ArrayList
        foreach ($t in $tops) {
            if ([int64]$t.Current.NativeWindowHandle -ne $mainHandle) { [void]$windows.Add($t) }
            else {
                $winCond = New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::Window)
                foreach ($child in @($t.FindAll($TS::Children, $winCond))) { [void]$windows.Add($child) }
            }
        }
        foreach ($w in $windows) {
            try {
                $buttons = @(Get-DialogButtonElements $w | ForEach-Object { $_.Current.Name } | Where-Object { $_ })
                $txtCond = New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, $CT::Text)
                $texts = @($w.FindAll($TS::Descendants, $txtCond) | ForEach-Object { $_.Current.Name } | Where-Object { $_ })
                # Revit keeps hidden helper windows (e.g. '<guid>Monitor') with no text and no buttons: not dialogs.
                if ($buttons.Count -eq 0 -and $texts.Count -eq 0) { continue }
                $result += [pscustomobject]@{
                    ProcessId = $procId
                    Handle    = [int64]$w.Current.NativeWindowHandle
                    Title     = $w.Current.Name
                    Text      = ($texts -join ' | ')
                    Buttons   = $buttons
                    Element   = $w
                }
            } catch { }
        }
    }
    return $result
}

function Invoke-RevitDialogButton {
    <# Clicks the first button whose name matches $ButtonPattern (regex). Returns the clicked name or $null. #>
    param([Parameter(Mandatory)]$Dialog, [Parameter(Mandatory)][string]$ButtonPattern)
    Initialize-Uia
    foreach ($b in @(Get-DialogButtonElements $Dialog.Element)) {
        $name = $b.Current.Name
        if ($name -and $name -match $ButtonPattern) {
            $pattern = $null
            if ($b.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$pattern)) {
                $pattern.Invoke()
                return $name
            }
            # DirectUI TaskDialog buttons (class CCPushButton) expose no Invoke pattern: click them.
            if (Invoke-ElementClick -Element $b -Window $Dialog.Element) { return $name }
        }
    }
    return $null
}

function Get-DialogButtonElements {
    <# Buttons, plus TaskDialog push buttons / command links that UIA reports as panes. #>
    param($Root)
    $AE = [System.Windows.Automation.AutomationElement]
    $all = @($Root.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition))
    return @($all | Where-Object {
        $_.Current.ControlType -eq [System.Windows.Automation.ControlType]::Button -or
        $_.Current.ClassName -match '^(CCPushButton|CCCommandLink)$'
    })
}

function Initialize-NativeInput {
    if ('RevitMcpNative' -as [type]) { return }
    Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class RevitMcpNative {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);
    public const uint LEFTDOWN = 0x0002, LEFTUP = 0x0004;
}
"@
}

function Invoke-ElementClick {
    <# Real left click at the element's centre (moves the user's mouse cursor). #>
    param($Element, $Window)
    Initialize-NativeInput
    $r = $Element.Current.BoundingRectangle
    if ($r.IsEmpty -or $r.Width -le 0) { return $false }
    $hwnd = [IntPtr][int64]$Window.Current.NativeWindowHandle
    if ($hwnd -ne [IntPtr]::Zero) { [void][RevitMcpNative]::SetForegroundWindow($hwnd); Start-Sleep -Milliseconds 150 }
    $x = [int]($r.X + $r.Width / 2); $y = [int]($r.Y + $r.Height / 2)
    [void][RevitMcpNative]::SetCursorPos($x, $y)
    Start-Sleep -Milliseconds 80
    [RevitMcpNative]::mouse_event([RevitMcpNative]::LEFTDOWN, 0, 0, 0, [UIntPtr]::Zero)
    [RevitMcpNative]::mouse_event([RevitMcpNative]::LEFTUP, 0, 0, 0, [UIntPtr]::Zero)
    Start-Sleep -Milliseconds 300
    return $true
}

# Safe auto-answers. Each rule only fires in its phase and only when the dialog matches.
# Button patterns are prefix matches: TaskDialog command links expose "label + description" as Name.
#   closing : deliberately empty. The add-in refuses to exit while any document is modified, so a
#             "save changes?" prompt during closing means something unexpected happened - it is
#             reported, never answered. A blocked close ends in a stop of the process only when the
#             add-in confirmed every document clean right before ExitRevit.
#   startup : the unsigned add-in prompt for RevitMCP (Load Once - never grants permanent trust),
#             and the plugin's own welcome dialog.
# UI Automation separates text controls with " | " and fields with newlines.
$addinRoots = (@($env:APPDATA, $env:ProgramData) | Where-Object { $_ } |
    ForEach-Object { [regex]::Escape((Join-Path $_ 'Autodesk\Revit\Addins')) }) -join '|'
$script:SafeDialogRules = @(
    # Closing a workshared local file always asks this (verified live on Revit 2024). Answered only
    # when the caller passes -ConfirmedClean, i.e. the add-in checked every document had no unsaved
    # change right before ExitRevit. "Close the local file" = keep the local as saved, no sync.
    @{ Phase = 'closing'; Name = 'local-not-synchronized-close-local'; RequiresClean = $true
       Match = 'not been synchronized with the central|尚未與中央'
       TitleMatch = 'Not Synchronized with Central|未與中央.*同步'
       Button = '(?s)^\s*(Close the local file|關閉本機檔案)' },
    @{ Phase = 'startup'; Name = 'unsigned-addin-RevitMCP-once'
       # Only the deployed RevitMCP DLL (Location line of the dialog), not anything named like it.
       Match = '(?:^|[\r\n|])[ \t]*(?:Location|位置)[ \t]*[:：][ \t]*(?:' + $addinRoots + ')\\20[0-9]{2}\\RevitMCP\\RevitMCP\.dll[ \t]*(?=$|[\r\n|])'
       TitleMatch = 'Security|安全'
       Button = '^\s*(Load Once|載入一次)(?=\s|$)' },
    @{ Phase = 'startup'; Name = 'plugin-welcome'
       Match = 'RevitMCP Plugin 已載入'
       Button = '(?s)^\s*(Close|關閉|OK|確定)' }
)

function Invoke-SafeDialogRules {
    <#
      Applies $SafeDialogRules for one phase. Returns objects describing what was
      clicked and what was left alone (unknown dialogs are never clicked).
    #>
    param([Parameter(Mandatory)][ValidateSet('closing', 'startup')][string]$Phase, [int[]]$ProcessId, [switch]$ConfirmedClean)
    $out = @()
    foreach ($d in @(Get-RevitDialogs -ProcessId $ProcessId)) {
        $haystack = "$($d.Title) | $($d.Text)"
        $handled = $false
        foreach ($r in $script:SafeDialogRules | Where-Object { $_.Phase -eq $Phase }) {
            if ($r.ContainsKey('RequiresClean') -and $r.RequiresClean -and -not $ConfirmedClean) { continue }
            if ($haystack -notmatch $r.Match) { continue }
            if ($r.ContainsKey('TitleMatch') -and $d.Title -notmatch $r.TitleMatch) { continue }
            $clicked = Invoke-RevitDialogButton -Dialog $d -ButtonPattern $r.Button
            if ($clicked) {
                $out += [pscustomobject]@{ Action = 'clicked'; Rule = $r.Name; Title = $d.Title; Button = $clicked; Text = $d.Text }
                $handled = $true
                break
            }
        }
        if (-not $handled) {
            $out += [pscustomobject]@{ Action = 'left'; Rule = $null; Title = $d.Title; Button = $null; Text = $d.Text; Buttons = ($d.Buttons -join ', ') }
        }
    }
    return $out
}

Export-ModuleMember -Function Get-RevitMcpDir, Get-RevitMcpPort, Invoke-RevitControl, Get-JsonProp, Get-ProcessAncestry, Get-ConnectionHolder, Get-SessionMcpNodeProcesses, Get-RevitDialogs, Invoke-RevitDialogButton, Invoke-SafeDialogRules
