<#
.SYNOPSIS
  List or click Revit dialogs through Windows UI Automation.

.DESCRIPTION
  Revit API code cannot reach every dialog (the unsigned add-in prompt appears before any
  add-in loads; some modal prompts block ExternalEvent entirely). This script inspects the
  Revit process's windows from outside and can press a button by name.

  Also see %APPDATA%\RevitMCP\dialog-log.jsonl: the add-in logs every Revit dialog it sees
  (DialogId + message). A DialogId can be auto-answered from inside Revit by adding it to
  %APPDATA%\RevitMCP\dialog-rules.json, e.g.
    [ { "DialogId": "TaskDialog_xxx", "Result": 1002, "When": "devcycle" } ]

.EXAMPLE
  .\scripts\revit-dialog.ps1 -List
  .\scripts\revit-dialog.ps1 -Click '^(Close|關閉)$' -Title 'Warning|警告'
  .\scripts\revit-dialog.ps1 -AutoSafe startup
#>
[CmdletBinding(DefaultParameterSetName = 'List')]
param(
    [Parameter(ParameterSetName = 'List')][switch]$List,
    [Parameter(ParameterSetName = 'Click', Mandatory)][string]$Click,
    [Parameter(ParameterSetName = 'Click')][string]$Title = '.',
    [Parameter(ParameterSetName = 'Auto', Mandatory)][ValidateSet('closing', 'startup')][string]$AutoSafe
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
Import-Module (Join-Path $PSScriptRoot 'revit-automation.psm1') -Force

switch ($PSCmdlet.ParameterSetName) {
    'List' {
        $d = @(Get-RevitDialogs)
        ConvertTo-Json -Depth 4 -InputObject @($d | Select-Object ProcessId, Handle, Title, Text, @{ n = 'Buttons'; e = { $_.Buttons -join ', ' } })
        exit 0
    }
    'Click' {
        foreach ($d in @(Get-RevitDialogs | Where-Object { $_.Title -match $Title })) {
            $clicked = Invoke-RevitDialogButton -Dialog $d -ButtonPattern $Click
            if ($clicked) {
                [ordered]@{ ok = $true; title = $d.Title; clicked = $clicked } | ConvertTo-Json
                exit 0
            }
        }
        [ordered]@{ ok = $false; error = "No Revit dialog with title ~ '$Title' has a button ~ '$Click'." } | ConvertTo-Json
        exit 1
    }
    'Auto' {
        ConvertTo-Json -Depth 4 -InputObject @(Invoke-SafeDialogRules -Phase $AutoSafe)
        exit 0
    }
}
