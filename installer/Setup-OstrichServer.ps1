<#
.SYNOPSIS
  Sets up the Ostrich server on this machine. Run by the Ostrich installer; can be
  re-run safely (upgrades and repairs).

.DESCRIPTION
  1. Installs PostgreSQL 17 (EDB installer) if it is not installed yet.
  2. Adds TimescaleDB (bundled with the installer) and tunes PostgreSQL for historian ingest.
  3. Creates or upgrades the 'ostrich' database, and the 'ostrich_app' login the server uses.
  4. Prepares PostgreSQL for backups (replication login, WAL archiving, WAL summaries).
  5. Writes %ProgramData%\Ostrich\server.json and installs the "Ostrich Server" and "Ostrich Backup" Windows services.
  6. Opens the web port in Windows Firewall and waits for the server to answer.
  7. With -SqlClients, allows personal SQL logins from those addresses (Set-OstrichSqlAccess.ps1).

  The PostgreSQL superuser password comes from the OSTRICH_PG_PASSWORD environment variable.
  A log is written to %ProgramData%\Ostrich\logs.
#>
[CmdletBinding()]
param(
  [Parameter(Mandatory)] [string] $InstallDir,
  [int]    $WebPort = 5080,
  [int]    $PgPort = 5432,
  [string] $PgRoot = "$env:ProgramFiles\PostgreSQL\17",
  [string] $PostgresInstaller,          # URL or local path of the EDB PostgreSQL 17 Windows x64 installer
  [string] $Database = 'ostrich',
  [string] $AppLogin = 'ostrich_app',
  [string] $SqlClients                  # remote SQL clients (Set-OstrichSqlAccess.ps1); not given = leave as is
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$dataDir = Join-Path $env:ProgramData 'Ostrich'
$logDir = Join-Path $dataDir 'logs'
New-Item -ItemType Directory -Force -Path $logDir | Out-Null
Start-Transcript -Path (Join-Path $logDir "setup-server-$(Get-Date -Format yyyyMMdd-HHmmss).log") | Out-Null

try {
  $password = $env:OSTRICH_PG_PASSWORD
  if ([string]::IsNullOrEmpty($password)) { throw 'The PostgreSQL superuser password was not given (OSTRICH_PG_PASSWORD).' }
  $env:PGPASSWORD = $password

  # WMI/CIM providers are broken on some machines ("Provider load failure", seen on a Windows 10
  # 1809 workstation). Nothing below needs WMI to succeed: every WMI call is best-effort, with a
  # registry or .NET fallback, so setup never stops on a broken provider.
  $osCaption = $null; $osVersion = [Environment]::OSVersion.Version.ToString()
  try { $os = Get-CimInstance Win32_OperatingSystem; $osCaption = $os.Caption; $osVersion = $os.Version }
  catch {
    try { $osCaption = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion').ProductName } catch { $osCaption = 'Windows (unknown edition)' }
    # Windows 11 still reports "Windows 10" in ProductName; build 22000+ is Windows 11.
    if ($osCaption -like 'Windows 10*' -and [Environment]::OSVersion.Version.Build -ge 22000) { $osCaption = $osCaption -replace 'Windows 10', 'Windows 11' }
  }
  Write-Host "OS: $osCaption ($osVersion), $([Environment]::ProcessorCount) CPUs"
  if ($osCaption -notmatch 'Windows Server 2022|Windows Server 2025|Windows 11') {
    Write-Warning "Untested OS. Supported: Windows Server 2022/2025 and Windows 11 Pro."
  }

  function Get-TotalRamMb {
    try { return [int]((Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory / 1MB) } catch { }
    try {
      Add-Type -AssemblyName Microsoft.VisualBasic
      return [int]((New-Object Microsoft.VisualBasic.Devices.ComputerInfo).TotalPhysicalMemory / 1MB)
    } catch { }
    Write-Warning 'Could not read the installed memory; tuning PostgreSQL for 8 GB.'
    return 8192
  }

  function Get-ServiceAccount([string] $Name) {
    # The registry holds the service's log-on account; no WMI needed.
    try { return (Get-ItemProperty "HKLM:\SYSTEM\CurrentControlSet\Services\$Name" -ErrorAction Stop).ObjectName } catch { return $null }
  }

  function Set-FirewallRule([string] $Name, [int] $Port, [string] $Profiles, [string] $RemoteAddress = 'Any') {
    # Replaces the inbound rule $Name. NetSecurity cmdlets first; netsh if their WMI provider fails.
    try {
      Get-NetFirewallRule -DisplayName $Name -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction Stop
      New-NetFirewallRule -DisplayName $Name -Group 'Ostrich' -Direction Inbound -Protocol TCP -LocalPort $Port `
        -Action Allow -Profile ($Profiles -split ',') -RemoteAddress $RemoteAddress -ErrorAction Stop | Out-Null
      return
    } catch { Write-Warning "Windows Firewall cmdlets failed ($($_.Exception.Message)); using netsh." }
    & netsh.exe advfirewall firewall delete rule name="$Name" | Out-Null
    & netsh.exe advfirewall firewall add rule name="$Name" dir=in action=allow protocol=TCP localport=$Port profile=$($Profiles.ToLower()) remoteip=$($RemoteAddress.ToLower()) | Out-Null
    if ($LASTEXITCODE -ne 0) {
      Write-Warning "Could not add firewall rule '$Name'. Other PCs may not reach port $Port until you allow it in Windows Defender Firewall."
    }
  }

  function Invoke-Psql([string] $Sql, [string] $Db = 'postgres') {
    # Windows PowerShell mangles double quotes inside native-command arguments, so the SQL
    # goes through a file (UTF-8 without BOM) instead of -c.
    $file = [IO.Path]::GetTempFileName()
    try {
      [IO.File]::WriteAllText($file, $Sql)
      $out = & "$PgRoot\bin\psql.exe" -h localhost -p $PgPort -U postgres -d $Db -v ON_ERROR_STOP=1 -X -q -t -A -f $file
      if ($LASTEXITCODE -ne 0) { throw "psql failed: $Sql" }
    } finally { Remove-Item $file -ErrorAction SilentlyContinue }
    return $out
  }

  function Get-PgService {
    Get-Service -ErrorAction SilentlyContinue | Where-Object { $_.Name -like 'postgresql*17*' } | Select-Object -First 1
  }

  # 1. PostgreSQL 17 --------------------------------------------------------------
  if (-not (Test-Path "$PgRoot\bin\postgres.exe")) {
    if (-not $PostgresInstaller) { throw "PostgreSQL 17 is not installed at $PgRoot and no installer was given." }
    $installer = $PostgresInstaller
    if ($PostgresInstaller -match '^https?://') {
      $installer = Join-Path $env:TEMP 'postgresql-17-windows-x64.exe'
      Write-Host "Downloading PostgreSQL 17 from $PostgresInstaller ..."
      try { Invoke-WebRequest $PostgresInstaller -OutFile $installer -UseBasicParsing }
      catch { throw "Could not download PostgreSQL ($($_.Exception.Message)). Download the PostgreSQL 17 Windows x64 installer from https://www.postgresql.org/download/windows/ and run the Ostrich installer again, choosing that file." }
    }
    if (-not (Test-Path $installer)) { throw "PostgreSQL installer not found: $installer" }
    Write-Host 'Installing PostgreSQL 17 (unattended, a few minutes)...'
    $p = Start-Process $installer -Wait -PassThru -ArgumentList @(
      '--mode', 'unattended', '--unattendedmodeui', 'none',
      '--superpassword', "`"$password`"", '--serverport', $PgPort,
      '--servicename', 'postgresql-x64-17', '--prefix', "`"$PgRoot`"",
      '--disable-components', 'stackbuilder,pgAdmin')
    if ($p.ExitCode -ne 0) { throw "PostgreSQL installer exited with code $($p.ExitCode). See %TEMP%\install-postgresql.log." }
  } else {
    Write-Host "PostgreSQL 17 found at $PgRoot"
  }
  $pgVersion = & "$PgRoot\bin\postgres.exe" --version
  if ($pgVersion -notmatch '\s17\.') { throw "PostgreSQL at $PgRoot is '$pgVersion'; Ostrich needs PostgreSQL 17." }
  Write-Host "PostgreSQL: $pgVersion"
  $service = Get-PgService
  if (-not $service) { throw 'No PostgreSQL 17 Windows service found.' }
  Set-Service $service.Name -StartupType Automatic
  if ($service.Status -ne 'Running') { Start-Service $service.Name }
  try { Invoke-Psql 'SELECT 1' | Out-Null } catch { throw 'Cannot sign in to PostgreSQL as postgres. Check the superuser password.' }

  # 2. TimescaleDB ---------------------------------------------------------------
  $tsZip = Join-Path $InstallDir 'setup\timescaledb.zip'
  $tsVersion = (Get-Content (Join-Path $InstallDir 'setup\timescaledb.version') -Raw).Trim()
  if (-not (Test-Path "$PgRoot\lib\timescaledb-$tsVersion.dll")) {
    Write-Host "Installing TimescaleDB $tsVersion..."
    $unzip = Join-Path $env:TEMP "ostrich-timescaledb-$tsVersion"
    if (Test-Path $unzip) { Remove-Item $unzip -Recurse -Force }
    # .NET directly: Expand-Archive breaks when PowerShell 7's module path leaks into Windows PowerShell.
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory($tsZip, $unzip)
    $dlls = Get-ChildItem $unzip -Recurse -Filter 'timescaledb*.dll'
    $ext  = Get-ChildItem $unzip -Recurse -Include 'timescaledb*.sql', 'timescaledb.control'
    if (-not $dlls -or -not $ext) { throw "Unexpected TimescaleDB archive layout in $unzip" }
    Stop-Service $service.Name
    $dlls | Copy-Item -Destination "$PgRoot\lib" -Force
    $ext  | Copy-Item -Destination "$PgRoot\share\extension" -Force
    Start-Service $service.Name
  }

  $preload = Invoke-Psql 'SHOW shared_preload_libraries'
  if ($preload -notmatch 'timescaledb') {
    Write-Host 'Preloading TimescaleDB and tuning PostgreSQL for this machine...'
    Invoke-Psql "ALTER SYSTEM SET shared_preload_libraries = 'timescaledb'" | Out-Null
    $ramMb = Get-TotalRamMb
    $cpus = [Environment]::ProcessorCount
    $settings = [ordered]@{
      'shared_buffers'                     = "$([Math]::Min([int]($ramMb * 0.25), 16384))MB"
      'effective_cache_size'               = "$([int]($ramMb * 0.5))MB"
      'maintenance_work_mem'               = '512MB'
      'work_mem'                           = '32MB'
      'max_wal_size'                       = '8GB'
      'min_wal_size'                       = '1GB'
      'checkpoint_timeout'                 = '15min'
      'checkpoint_completion_target'       = '0.9'
      'wal_compression'                    = 'on'
      'max_worker_processes'               = "$([Math]::Max(16, $cpus + 8))"
      'max_parallel_workers'               = "$cpus"
      'max_parallel_workers_per_gather'    = "$([Math]::Max(2, [int]($cpus / 2)))"
      'timescaledb.max_background_workers' = '8'
      'random_page_cost'                   = '1.1'
      'timezone'                           = 'UTC'
    }
    foreach ($k in $settings.Keys) { Invoke-Psql "ALTER SYSTEM SET $k = '$($settings[$k])'" | Out-Null }
    Restart-Service $service.Name
    Start-Sleep -Seconds 3
  }

  # 3. Database, schema and the server's login ------------------------------------
  $serverJson = Join-Path $dataDir 'server.json'
  $appPassword = $null
  if (Test-Path $serverJson) {
    $existing = Get-Content $serverJson -Raw | ConvertFrom-Json
    if ($existing.ConnectionStrings.Ostrich -match 'Password=([^;]+)') { $appPassword = $Matches[1] }
  }
  if (-not $appPassword) {
    $chars = [char[]]'ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789'
    $bytes = New-Object byte[] 32
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    $appPassword = -join ($bytes | ForEach-Object { $chars[$_ % $chars.Length] })
  }
  $env:OSTRICH_APP_PASSWORD = $appPassword
  Write-Host 'Creating or upgrading the Ostrich database...'
  & "$InstallDir\migrator\ostrich-migrate.exe" --connection "Host=localhost;Port=$PgPort;Username=postgres;Database=$Database" --create-database --app-login $AppLogin
  if ($LASTEXITCODE -ne 0) { throw 'Database migration failed (see the output above).' }
  Remove-Item Env:\OSTRICH_APP_PASSWORD

  # 3b. Backups: replication login, WAL archiving and summaries ------------------
  # PostgreSQL copies each finished WAL file to a local spool through archive_command; the
  # Ostrich Backup service ships the spool to the backup drive. Until backups are turned on in
  # the web interface the archive command keeps nothing.
  Write-Host 'Preparing PostgreSQL for backups...'
  $backupJson = Join-Path $dataDir 'backup.json'
  $backupPassword = $null
  if (Test-Path $backupJson) {
    try { $backupPassword = (Get-Content $backupJson -Raw | ConvertFrom-Json).replicationPassword } catch { }
  }
  if (-not $backupPassword) {
    $chars = [char[]]'ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789'
    $bytes = New-Object byte[] 32
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    $backupPassword = -join ($bytes | ForEach-Object { $chars[$_ % $chars.Length] })
  }
  $exists = Invoke-Psql "SELECT 1 FROM pg_roles WHERE rolname = 'ostrich_backup'"
  $verb = if ($exists -eq '1') { 'ALTER' } else { 'CREATE' }
  Invoke-Psql "$verb ROLE ostrich_backup LOGIN REPLICATION PASSWORD '$backupPassword'" | Out-Null
  Invoke-Psql "GRANT pg_read_all_data TO ostrich_backup" | Out-Null
  ([ordered]@{
    pgBin = "$PgRoot\bin"; pgHost = 'localhost'; pgPort = $PgPort
    replicationUser = 'ostrich_backup'; replicationPassword = $backupPassword
  }) | ConvertTo-Json | Set-Content -Path $backupJson -Encoding UTF8
  & icacls.exe $backupJson /inheritance:r /grant:r 'SYSTEM:(F)' '*S-1-5-32-544:(F)' | Out-Null

  # pg_basebackup connects over a replication connection from this machine.
  $hba = Join-Path (Invoke-Psql 'SHOW data_directory') 'pg_hba.conf'
  $hbaText = Get-Content $hba -Raw
  if ($hbaText -notmatch '(?m)^\s*host\s+replication\s+(all|ostrich_backup)\s+127\.0\.0\.1/32') {
    Add-Content -Path $hba -Value "`r`n# Ostrich Backup service`r`nhost    replication     ostrich_backup  127.0.0.1/32            scram-sha-256`r`nhost    replication     ostrich_backup  ::1/128                 scram-sha-256"
  }

  # The spool must be writable by PostgreSQL's service account, which runs archive_command.
  $spool = Join-Path $dataDir 'wal-spool'
  New-Item -ItemType Directory -Force -Path $spool | Out-Null
  $pgAccount = Get-ServiceAccount $service.Name
  if (-not $pgAccount) { $pgAccount = 'NT AUTHORITY\NetworkService' }
  & icacls.exe $spool /grant "$($pgAccount):(OI)(CI)M" | Out-Null
  Write-Host "WAL spool $spool (writable by $pgAccount)"

  $exe = Join-Path $InstallDir 'backup\ostrich-backup.exe'
  # Skips quietly if Ostrich is uninstalled, so PostgreSQL never stalls on a missing program.
  $archiveCommand = "if not exist `"$exe`" (exit /b 0) else (`"$exe`" archive-wal `"%p`" `"%f`")"
  $needRestart = (Invoke-Psql 'SHOW archive_mode') -ne 'on'
  foreach ($kv in @(@('archive_mode', 'on'), @('archive_timeout', '60s'), @('summarize_wal', 'on'), @('wal_level', 'replica'))) {
    Invoke-Psql "ALTER SYSTEM SET $($kv[0]) = '$($kv[1])'" | Out-Null
  }
  Invoke-Psql ("ALTER SYSTEM SET archive_command = '" + $archiveCommand.Replace("'", "''") + "'") | Out-Null
  if ($needRestart) {
    Write-Host 'Restarting PostgreSQL to turn on WAL archiving...'
    Restart-Service $service.Name -Force
    Start-Sleep -Seconds 3
  } else {
    Invoke-Psql 'SELECT pg_reload_conf()' | Out-Null
  }

  # 4. Configuration file and Windows service ------------------------------------
  $config = [ordered]@{
    Urls = "http://*:$WebPort"
    ConnectionStrings = [ordered]@{ Ostrich = "Host=localhost;Port=$PgPort;Username=$AppLogin;Password=$appPassword;Database=$Database" }
  }
  $config | ConvertTo-Json | Set-Content -Path $serverJson -Encoding UTF8
  # Only SYSTEM and administrators can read the database password.
  & icacls.exe $serverJson /inheritance:r /grant:r 'SYSTEM:(F)' '*S-1-5-32-544:(F)' | Out-Null

  $svcName = 'OstrichServer'
  $exe = Join-Path $InstallDir 'server\Ostrich.Server.exe'
  if (Get-Service $svcName -ErrorAction SilentlyContinue) {
    Stop-Service $svcName -Force -ErrorAction SilentlyContinue
    & sc.exe config $svcName binPath= "`"$exe`"" start= delayed-auto depend= $($service.Name) | Out-Null
  } else {
    New-Service -Name $svcName -BinaryPathName "`"$exe`"" -DisplayName 'Ostrich Server' -StartupType Automatic `
      -Description 'Ostrich historian: configuration web interface and API.' -DependsOn $service.Name | Out-Null
    & sc.exe config $svcName start= delayed-auto | Out-Null
  }
  & sc.exe failure $svcName reset= 86400 actions= restart/5000/restart/10000/restart/60000 | Out-Null
  Start-Service $svcName

  # 4b. Backup service ----------------------------------------------------------
  $bkName = 'OstrichBackup'
  $bkExe = Join-Path $InstallDir 'backup\ostrich-backup.exe'
  if (Get-Service $bkName -ErrorAction SilentlyContinue) {
    Stop-Service $bkName -Force -ErrorAction SilentlyContinue
    & sc.exe config $bkName binPath= "`"$bkExe`"" start= delayed-auto depend= $($service.Name) | Out-Null
  } else {
    New-Service -Name $bkName -BinaryPathName "`"$bkExe`"" -DisplayName 'Ostrich Backup' -StartupType Automatic `
      -Description 'Ostrich historian: scheduled database backups and write-ahead log archiving to a backup drive or share.' -DependsOn $service.Name | Out-Null
    & sc.exe config $bkName start= delayed-auto | Out-Null
  }
  & sc.exe failure $bkName reset= 86400 actions= restart/10000/restart/30000/restart/60000 | Out-Null
  Start-Service $bkName

  # 5. Firewall and health check -------------------------------------------------
  $rule = "Ostrich Server (TCP $WebPort)"
  # Rules for an earlier web port.
  try {
    Get-NetFirewallRule -Group 'Ostrich' -ErrorAction SilentlyContinue |
      Where-Object { $_.DisplayName -like 'Ostrich Server*' -and $_.DisplayName -notlike "$rule*" } | Remove-NetFirewallRule -ErrorAction SilentlyContinue
  } catch { }
  Set-FirewallRule $rule $WebPort 'Domain,Private'
  # Many site and test machines sit on a network Windows classes as Public: allow the local subnet there.
  Set-FirewallRule "$rule, Public network, local subnet" $WebPort 'Public' 'LocalSubnet'
  # Information only.
  try {
    Get-NetConnectionProfile -ErrorAction Stop | ForEach-Object { Write-Host "Network '$($_.Name)' ($($_.InterfaceAlias)) is $($_.NetworkCategory)" }
  } catch { Write-Host "(Could not read the network profiles: $($_.Exception.Message). Not needed for setup.)" }

  # 5b. Remote SQL clients (Ignition, Power BI, Python on other PCs) ---------------
  if ($PSBoundParameters.ContainsKey('SqlClients')) {
    & (Join-Path $PSScriptRoot 'Set-OstrichSqlAccess.ps1') -Clients $SqlClients -PgPort $PgPort -PgRoot $PgRoot -Database $Database
  }

  $ok = $false
  for ($i = 0; $i -lt 60 -and -not $ok; $i++) {
    try { $ok = (Invoke-WebRequest "http://localhost:$WebPort/health" -UseBasicParsing -TimeoutSec 5).StatusCode -eq 200 } catch { Start-Sleep -Seconds 1 }
  }
  if (-not $ok) { throw "The Ostrich Server service started but http://localhost:$WebPort/health does not answer. Check the Windows Event Log (Application)." }
  Write-Host "Ostrich is running: http://localhost:$WebPort/"
  exit 0
}
catch {
  Write-Host "ERROR: $($_.Exception.Message)"
  exit 1
}
finally {
  Remove-Item Env:\PGPASSWORD -ErrorAction SilentlyContinue
  Stop-Transcript | Out-Null
}
