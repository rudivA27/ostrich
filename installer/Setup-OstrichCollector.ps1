<#
.SYNOPSIS
  Installs or updates the "Ostrich Collector" Windows service. Run by the Ostrich installer.
.DESCRIPTION
  Writes %ProgramData%\Ostrich\collector.json (server address, collector name) and (re)creates
  the service. On first start the collector enrols with the Ostrich Server; an engineer then
  approves it on the server's Collectors page. Settings already in collector.json are kept;
  only ServerUrl is replaced when one is given.
#>
[CmdletBinding()]
param(
  [Parameter(Mandatory)] [string] $InstallDir,
  [string] $ServerUrl = ''
)
$ErrorActionPreference = 'Stop'
$dataDir = Join-Path $env:ProgramData 'Ostrich'
$logDir = Join-Path $dataDir 'logs'
New-Item -ItemType Directory -Force -Path $logDir | Out-Null
Start-Transcript -Path (Join-Path $logDir "setup-collector-$(Get-Date -Format yyyyMMdd-HHmmss).log") | Out-Null
try {
  $svcName = 'OstrichCollector'
  $exe = Join-Path $InstallDir 'collector\Ostrich.Collector.exe'

  $configPath = Join-Path $dataDir 'collector.json'
  $config = [ordered]@{ Collector = [ordered]@{} }
  if (Test-Path $configPath) {
    $existing = Get-Content $configPath -Raw | ConvertFrom-Json
    if ($existing.Collector) {
      foreach ($p in $existing.Collector.PSObject.Properties) { $config.Collector[$p.Name] = $p.Value }
    }
  }
  if ($ServerUrl) {
    if (-not $ServerUrl.EndsWith('/')) { $ServerUrl += '/' }
    $config.Collector['ServerUrl'] = $ServerUrl
  }
  if (-not $config.Collector['ServerUrl']) { $config.Collector['ServerUrl'] = 'http://localhost:5080/' }
  if (-not $config.Collector['Name']) { $config.Collector['Name'] = $env:COMPUTERNAME }
  $config | ConvertTo-Json -Depth 5 | Set-Content -Path $configPath -Encoding UTF8
  Write-Host "Collector '$($config.Collector['Name'])' sends to $($config.Collector['ServerUrl'])"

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
  Write-Host 'Ostrich Collector service is running. Approve it on the Collectors page of the Ostrich web interface.'
  exit 0
}
catch { Write-Host "ERROR: $($_.Exception.Message)"; exit 1 }
finally { Stop-Transcript | Out-Null }
