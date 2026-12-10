<#
.SYNOPSIS
  Sets up a Windows machine as an Ostrich development or load-test server:
  PostgreSQL 17 + TimescaleDB, tuned for historian ingest, with the Ostrich schema.

.DESCRIPTION
  Supported: Windows Server 2022, Windows Server 2025, Windows 11 Pro (64-bit).
  Run from an elevated PowerShell prompt.

  1. Installs PostgreSQL 17 (EDB installer) unless it is already installed.
  2. Downloads the TimescaleDB Windows build from GitHub and copies it into PostgreSQL.
  3. Preloads TimescaleDB and applies ingest-friendly settings sized to this machine.
  4. Creates the 'ostrich' database and applies the Ostrich migrations.

.EXAMPLE
  .\Install-OstrichDevServer.ps1 -PostgresInstallerUrl https://get.enterprisedb.com/postgresql/postgresql-17.7-1-windows-x64.exe -SuperuserPassword (Read-Host -AsSecureString)

.EXAMPLE
  # PostgreSQL already installed (for example on a GitHub Actions runner)
  .\Install-OstrichDevServer.ps1 -PgRoot $env:PGROOT -SuperuserPassword (ConvertTo-SecureString 'root' -AsPlainText -Force)
#>
[CmdletBinding()]
param(
  [Parameter(Mandatory)] [securestring] $SuperuserPassword,
  [string] $PgRoot = "$env:ProgramFiles\PostgreSQL\17",
  [string] $PostgresInstallerUrl,
  [string] $TimescaleVersion = '2.32.2',
  [int]    $Port = 5432,
  [string] $Database = 'ostrich',
  [string] $RepoRoot = (Resolve-Path "$PSScriptRoot\..\..").Path,
  [switch] $SkipTuning
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$ProgressPreference = 'SilentlyContinue'

function Assert-Admin {
  $id = [Security.Principal.WindowsIdentity]::GetCurrent()
  if (-not ([Security.Principal.WindowsPrincipal]$id).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this script from an elevated (Administrator) PowerShell prompt.'
  }
}

function Assert-SupportedOs {
  $os = Get-CimInstance Win32_OperatingSystem
  $ok = ($os.Caption -match 'Windows Server 2022|Windows Server 2025|Windows 11 Pro|Windows 11 Enterprise') -and [Environment]::Is64BitOperatingSystem
  if (-not $ok) { Write-Warning "Untested OS: $($os.Caption). Supported: Windows Server 2022/2025, Windows 11 Pro." }
  Write-Host "OS: $($os.Caption) ($($os.Version))"
}

function Get-PlainPassword([securestring] $s) {
  [Runtime.InteropServices.Marshal]::PtrToStringBSTR([Runtime.InteropServices.Marshal]::SecureStringToBSTR($s))
}

function Get-PgService {
  Get-Service -ErrorAction SilentlyContinue | Where-Object { $_.Name -like 'postgresql*17*' } | Select-Object -First 1
}

function Invoke-Psql([string] $Sql, [string] $Db = 'postgres') {
  & "$PgRoot\bin\psql.exe" -h localhost -p $Port -U postgres -d $Db -v ON_ERROR_STOP=1 -X -q -t -A -c $Sql
  if ($LASTEXITCODE -ne 0) { throw "psql failed: $Sql" }
}

Assert-Admin
Assert-SupportedOs
$password = Get-PlainPassword $SuperuserPassword
$env:PGPASSWORD = $password

# 1. PostgreSQL ------------------------------------------------------------------
if (-not (Test-Path "$PgRoot\bin\postgres.exe")) {
  if (-not $PostgresInstallerUrl) { throw "PostgreSQL 17 not found at $PgRoot. Pass -PostgresInstallerUrl (EDB PostgreSQL 17 Windows x64 installer)." }
  $installer = Join-Path $env:TEMP 'postgresql-17-installer.exe'
  Write-Host "Downloading PostgreSQL installer..."
  Invoke-WebRequest $PostgresInstallerUrl -OutFile $installer
  Write-Host "Installing PostgreSQL 17 (unattended)..."
  $p = Start-Process $installer -Wait -PassThru -ArgumentList @(
    '--mode', 'unattended', '--unattendedmodeui', 'none',
    '--superpassword', $password, '--serverport', $Port,
    '--servicename', 'postgresql-x64-17', '--prefix', "`"$PgRoot`"",
    '--disable-components', 'stackbuilder')
  if ($p.ExitCode -ne 0) { throw "PostgreSQL installer exited with $($p.ExitCode)" }
}

$pgVersion = & "$PgRoot\bin\postgres.exe" --version
if ($pgVersion -notmatch '\s17\.') { throw "PostgreSQL at $PgRoot is '$pgVersion'; Ostrich needs PostgreSQL 17." }
Write-Host "PostgreSQL: $pgVersion"

$service = Get-PgService
if (-not $service) { throw 'No PostgreSQL 17 Windows service found.' }
Set-Service $service.Name -StartupType Automatic
Write-Host "PostgreSQL service: $($service.Name)"

# 2. TimescaleDB -----------------------------------------------------------------
$zipUrl = "https://github.com/timescale/timescaledb/releases/download/$TimescaleVersion/timescaledb-postgresql-17-windows-amd64.zip"
$zip = Join-Path $env:TEMP "timescaledb-$TimescaleVersion.zip"
$unzip = Join-Path $env:TEMP "timescaledb-$TimescaleVersion"
Write-Host "Downloading TimescaleDB $TimescaleVersion for Windows..."
Invoke-WebRequest $zipUrl -OutFile $zip
if (Test-Path $unzip) { Remove-Item $unzip -Recurse -Force }
Expand-Archive $zip -DestinationPath $unzip

Stop-Service $service.Name
$dlls = Get-ChildItem $unzip -Recurse -Filter 'timescaledb*.dll'
$ext  = Get-ChildItem $unzip -Recurse -Include 'timescaledb*.sql', 'timescaledb.control'
if (-not $dlls -or -not $ext) { throw "Unexpected TimescaleDB archive layout in $unzip" }
$dlls | Copy-Item -Destination "$PgRoot\lib" -Force
$ext  | Copy-Item -Destination "$PgRoot\share\extension" -Force
Write-Host "Copied $($dlls.Count) libraries and $($ext.Count) extension files."
Start-Service $service.Name

# 3. Settings --------------------------------------------------------------------
Invoke-Psql "ALTER SYSTEM SET shared_preload_libraries = 'timescaledb'"
if (-not $SkipTuning) {
  $ramMb = [int]((Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory / 1MB)
  $cpus  = [Environment]::ProcessorCount
  $shared = [Math]::Min([int]($ramMb * 0.25), 16384)
  $settings = [ordered]@{
    'shared_buffers'                   = "${shared}MB"
    'effective_cache_size'             = "$([int]($ramMb * 0.5))MB"
    'maintenance_work_mem'             = '1GB'
    'work_mem'                         = '32MB'
    'max_wal_size'                     = '16GB'
    'min_wal_size'                     = '2GB'
    'checkpoint_timeout'               = '15min'
    'checkpoint_completion_target'     = '0.9'
    'wal_compression'                  = 'on'
    'wal_buffers'                      = '64MB'
    'max_worker_processes'             = "$([Math]::Max(16, $cpus + 8))"
    'max_parallel_workers'             = "$cpus"
    'max_parallel_workers_per_gather'  = "$([Math]::Max(2, [int]($cpus / 2)))"
    'timescaledb.max_background_workers' = '8'
    'random_page_cost'                 = '1.1'
    'timezone'                         = 'UTC'
  }
  foreach ($k in $settings.Keys) { Invoke-Psql "ALTER SYSTEM SET $k = '$($settings[$k])'" }
  Write-Host "Tuned for $ramMb MB RAM and $cpus CPUs."
}
Restart-Service $service.Name
Start-Sleep -Seconds 3

# 4. Database and schema ---------------------------------------------------------
$conn = "Host=localhost;Port=$Port;Username=postgres;Password=$password;Database=$Database"
Push-Location $RepoRoot
try {
  dotnet run --project src/Ostrich.Migrator -c Release -- --connection $conn --create-database
  if ($LASTEXITCODE -ne 0) { throw 'Migrations failed.' }
} finally { Pop-Location }

$version = Invoke-Psql "SELECT extversion FROM pg_extension WHERE extname = 'timescaledb'" $Database
Write-Host "Ready: database '$Database' on port $Port with TimescaleDB $version."
