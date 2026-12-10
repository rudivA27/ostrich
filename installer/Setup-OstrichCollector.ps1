<#
.SYNOPSIS
  Installs or updates the "Ostrich Collector" Windows service. Run by the Ostrich installer.
  In this release the collector only proves the service host runs; OPC UA collection arrives in phase 1.
#>
[CmdletBinding()]
param([Parameter(Mandatory)] [string] $InstallDir)
$ErrorActionPreference = 'Stop'
$logDir = Join-Path $env:ProgramData 'Ostrich\logs'
New-Item -ItemType Directory -Force -Path $logDir | Out-Null
Start-Transcript -Path (Join-Path $logDir "setup-collector-$(Get-Date -Format yyyyMMdd-HHmmss).log") | Out-Null
try {
  $svcName = 'OstrichCollector'
  $exe = Join-Path $InstallDir 'collector\Ostrich.Collector.exe'
  if (Get-Service $svcName -ErrorAction SilentlyContinue) {
    Stop-Service $svcName -Force -ErrorAction SilentlyContinue
    & sc.exe config $svcName binPath= "`"$exe`"" start= delayed-auto | Out-Null
  } else {
    New-Service -Name $svcName -BinaryPathName "`"$exe`"" -DisplayName 'Ostrich Collector' -StartupType Automatic `
      -Description 'Ostrich historian: collects data from OPC UA servers with store-and-forward.' | Out-Null
    & sc.exe config $svcName start= delayed-auto | Out-Null
  }
  & sc.exe failure $svcName reset= 86400 actions= restart/5000/restart/10000/restart/60000 | Out-Null
  Start-Service $svcName
  Write-Host 'Ostrich Collector service is running.'
  exit 0
}
catch { Write-Host "ERROR: $($_.Exception.Message)"; exit 1 }
finally { Stop-Transcript | Out-Null }
