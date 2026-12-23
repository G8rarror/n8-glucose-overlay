# Allows one Prometheus server to read N8's /metrics through Windows Firewall. Run as administrator.
#   powershell -ExecutionPolicy Bypass -File .\Allow-Metrics.ps1 -AllowFrom 192.168.0.50
# The rule is limited to: inbound TCP on one port, the installed N8 program, the given address(es), Private networks.
# Remove it with -Remove.
param(
    [string[]]$AllowFrom = @('192.168.0.50'),
    [int]$Port = 9102,
    [string]$Program = (Join-Path $env:LOCALAPPDATA 'Programs\N8 Glucose Overlay\N8GlucoseOverlay.exe'),
    [switch]$Remove
)
$ErrorActionPreference = 'Stop'
$name = 'N8 Glucose Overlay - Prometheus metrics'
$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) { throw 'Run this script as administrator.' }
Get-NetFirewallRule -DisplayName $name -ErrorAction SilentlyContinue | Remove-NetFirewallRule
if ($Remove) { Write-Host "Removed '$name'."; exit 0 }
foreach ($a in $AllowFrom) { [void][Net.IPAddress]::Parse($a) }
if (-not (Test-Path -LiteralPath $Program)) { throw "N8 is not installed at $Program. Pass -Program." }
New-NetFirewallRule -DisplayName $name -Direction Inbound -Action Allow -Protocol TCP -LocalPort $Port `
    -RemoteAddress $AllowFrom -Program $Program -Profile Private | Out-Null
Write-Host "Added '$name': TCP $Port from $($AllowFrom -join ', ') to $Program (Private networks)."
# A "block" answer to an earlier Windows Firewall prompt would override the rule above; report any.
$blocks = Get-NetFirewallApplicationFilter -Program $Program -ErrorAction SilentlyContinue | Get-NetFirewallRule | Where-Object { $_.Action -eq 'Block' -and $_.Enabled -eq 'True' }
foreach ($b in $blocks) { Write-Warning "Block rule also matches N8 and wins over the allow rule: '$($b.DisplayName)'. Disable it in Windows Defender Firewall if metrics are unreachable." }
