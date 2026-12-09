<#
.SYNOPSIS
  Runs the Ostrich load test (default: 40,000 tags, unfiltered, 72 hours) and
  saves system information next to the metrics and summary.

.EXAMPLE
  .\Start-OstrichLoadTest.ps1 -Password (Read-Host -AsSecureString)

.EXAMPLE
  # 10-minute smoke test with filtering emulated (10% of analogue samples stored)
  .\Start-OstrichLoadTest.ps1 -Password $pw -Duration 10m -StoreRatio 0.1
#>
[CmdletBinding()]
param(
  [Parameter(Mandatory)] [securestring] $Password,
  [string] $Server = 'localhost',
  [int]    $Port = 5432,
  [string] $Username = 'postgres',
  [string] $Database = 'ostrich',
  [string] $Duration = '72h',
  [int]    $Tags = 40000,
  [double] $StoreRatio = 1.0,
  [int]    $Writers = 4,
  [string] $OutDir = (Join-Path (Get-Location) "loadtest-results\$(Get-Date -Format yyyyMMdd-HHmmss)"),
  [string] $RepoRoot = (Resolve-Path "$PSScriptRoot\..\..").Path
)

$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

$plain = [Runtime.InteropServices.Marshal]::PtrToStringBSTR([Runtime.InteropServices.Marshal]::SecureStringToBSTR($Password))
$conn = "Host=$Server;Port=$Port;Username=$Username;Password=$plain;Database=$Database"

# Record the machine the result belongs to.
$os  = Get-CimInstance Win32_OperatingSystem
$cpu = Get-CimInstance Win32_Processor | Select-Object -First 1
$cs  = Get-CimInstance Win32_ComputerSystem
$disks = Get-PhysicalDisk -ErrorAction SilentlyContinue | Select-Object FriendlyName, MediaType, BusType, @{n='SizeGB';e={[int]($_.Size/1GB)}}
[ordered]@{
  machine = $env:COMPUTERNAME
  os = "$($os.Caption) $($os.Version)"
  cpu = $cpu.Name
  logical_cpus = [Environment]::ProcessorCount
  ram_gb = [math]::Round($cs.TotalPhysicalMemory / 1GB, 1)
  disks = $disks
  power_plan = (powercfg /getactivescheme) -join ''
} | ConvertTo-Json -Depth 4 | Set-Content (Join-Path $OutDir 'system.json')

Write-Host "Building load generator..."
dotnet publish "$RepoRoot\tools\Ostrich.LoadGen" -c Release -o "$OutDir\bin" --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }

Write-Host "Starting load test: $Tags tags, store ratio $StoreRatio, $Duration. Results in $OutDir"
& "$OutDir\bin\ostrich-loadgen.exe" --connection $conn --tags $Tags --store-ratio $StoreRatio `
  --duration $Duration --writers $Writers --out $OutDir
$code = $LASTEXITCODE
Write-Host ($(if ($code -eq 0) { 'Load test PASSED.' } else { "Load test FAILED (exit $code)." }))
exit $code
