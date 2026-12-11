# Read-only post-update verification. First warm /stage over validated HTTPS.
[CmdletBinding()]
param([switch]$InventoryOnly)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
if ($env:COMPUTERNAME -ne 'SK-CICD-1C-01') { throw 'Unexpected host.' }

Import-Module WebAdministration
$site = Get-Website -Name 'BuildSystemApi'
if ($site.State -ne 'Started' -or $site.ApplicationPool -ne 'BuildSystemApi') {
    throw 'Unexpected BuildSystem IIS state.'
}
$pool = Get-Item -LiteralPath 'IIS:\AppPools\BuildSystemApi'
if ($pool.enable32BitAppOnWin64) { throw 'Expected a 64-bit IIS worker.' }
$dotnet = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
$runtimes = & $dotnet --list-runtimes
if ($LASTEXITCODE -ne 0) { throw 'Runtime inventory failed.' }
$floor = [version]'10.0.16'
$inventory = @{}
foreach ($name in 'Microsoft.AspNetCore.App', 'Microsoft.NETCore.App') {
    $versions = @(foreach ($line in $runtimes) {
        if ($line -match ('^' + [regex]::Escape($name) + ' (10\.0\.\d+) \[')) { [version]$Matches[1] }
    })
    $inventory[$name] = $versions | Sort-Object -Descending | Select-Object -First 1
}

$assembly = Join-Path $env:windir 'System32\inetsrv\Microsoft.Web.Administration.dll'
Add-Type -Path $assembly
$manager = [Microsoft.Web.Administration.ServerManager]::new()
try {
    $workers = @($manager.WorkerProcesses | Where-Object AppPoolName -eq 'BuildSystemApi' |
        Select-Object -ExpandProperty ProcessId)
} finally { $manager.Dispose() }
$coreClr = $null
if ($workers.Count -eq 1 -and $workers[0] -match '^\d+$') {
    $process = Get-Process -Id ([int]$workers[0]) -ErrorAction Stop
    $module = $process.Modules | Where-Object { $_.ModuleName -eq 'coreclr.dll' } | Select-Object -First 1
    if ($module -and $module.FileName -match '\\shared\\Microsoft\.NETCore\.App\\(10\.0\.\d+)\\coreclr\.dll$') {
        $coreClr = [version]$Matches[1]
    }
}
$patched = $inventory['Microsoft.AspNetCore.App'] -ge $floor -and
    $inventory['Microsoft.NETCore.App'] -ge $floor -and $coreClr -ge $floor
[pscustomobject]@{
    InstalledAspNetCore = [string]$inventory['Microsoft.AspNetCore.App']
    InstalledNetCore = [string]$inventory['Microsoft.NETCore.App']
    WorkerCount = $workers.Count
    WorkerCoreClr = [string]$coreClr
    MeetsRuntimeFloor = [bool]$patched
} | ConvertTo-Json -Compress
if (-not $InventoryOnly -and -not $patched) { exit 2 }
# CoreCLR version does not prove which managed ASP.NET assemblies were loaded;
# pair this with app-level startup diagnostics and the HTTPS acceptance checks.
exit 0
