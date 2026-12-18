#requires -Version 7
param([string]$ReportPath)
$ErrorActionPreference = 'Stop'
$module = Import-Module "$PSScriptRoot/revit-automation.psm1" -Force -PassThru
& $module {
    param($report)
    # Shadow both UI operations in this scope. Never enumerate or click real windows.
    function Get-RevitDialogs { param($ProcessId) $fixture }
    function Invoke-RevitDialogButton {
        param($Dialog, $ButtonPattern)
        $Dialog.Buttons -match $ButtonPattern | Select-Object -First 1
    }
    function Test-DialogRule($title, $body, $button, $expected, $phase='startup', $clean=$false) {
        $fixture = [pscustomobject]@{ Title=$title; Text=$body; Buttons=@($button) }
        $result = Invoke-SafeDialogRules -Phase $phase -ConfirmedClean:$clean
        if ($result.Action -ne $expected) {
            throw "Expected $expected, got $($result.Action) for $title / $body / $button"
        }
        "PASS $title / $button -> $expected"
    }
    $path = "$env:APPDATA\Autodesk\Revit\Addins\2024\RevitMCP\RevitMCP.dll"
    foreach ($suffix in '.backup.dll', '.old', 'x', '\other.dll', ' .dll') {
        Test-DialogRule Security "Location: $path$suffix" 'Load Once' left
    }
    Test-DialogRule Security "Location: $path" 'Load Once' clicked
    Test-DialogRule Security "Location: $env:ProgramData\Autodesk\Revit\Addins\2024\RevitMCP\RevitMCP.dll" 'Load Once' clicked
    Test-DialogRule Security "Location: $path" 'Load OnceMore' left
    Test-DialogRule Security "Name: $path" 'Load Once' left
    Test-DialogRule Security "Location: C:\Temp\Addins\2024\RevitMCP\RevitMCP.dll" 'Load Once' left
    Test-DialogRule Security "Location: $path" 'Always Load' left
    Test-DialogRule Unknown "Location: $path" 'Load Once' left
    Test-DialogRule 安全 "位置：$path | 其他" 載入一次 clicked
    $title = 'Local Changes Not Synchronized with Central'
    $body = 'not been synchronized with the central'
    Test-DialogRule $title $body 'Close the local file' left closing
    Test-DialogRule $title $body 'Close the local file' clicked closing $true
    Test-DialogRule $title $body 'Synchronize with central' left closing $true
    Test-DialogRule 'Save changes?' Save No left closing $true
    if ($report) {
        $d = (Get-Content -LiteralPath $report -Raw | ConvertFrom-Json).dialogs |
            Where-Object Rule -eq 'unsigned-addin-RevitMCP-once' | Select-Object -First 1
        Test-DialogRule $d.Title $d.Text $d.Button clicked
    }
} $ReportPath
