<#
.SYNOPSIS
  Allows (or stops) SQL clients on other PCs, such as Ignition, Power BI or Python, to connect
  to the Ostrich database with personal read-only SQL logins.

.DESCRIPTION
  Run by the Ostrich installer (/SQLCLIENTS=...), and can be run again by hand as administrator.
  - pg_hba.conf: a managed block lets only members of ostrich_sql_login (the personal logins
    made on the Account page) connect to the Ostrich database from the given addresses, with
    scram-sha-256 passwords. The server's own login, the backup login and postgres stay local-only.
  - Windows Firewall: rule "Ostrich SQL (TCP <port>)" for the same addresses.
  - PostgreSQL listens on all addresses (restarted only if it did not already).
  - The setting is recorded in ostrich.instance_setting 'sql.remote_clients' (Account page).

  Clients: IPv4/IPv6 addresses or subnets (CIDR), comma or semicolon separated, and/or the word
  LocalSubnet. 'none' or an empty value removes remote access.

  The PostgreSQL superuser password comes from OSTRICH_PG_PASSWORD, or is asked for.

.EXAMPLE
  .\Set-OstrichSqlAccess.ps1 -Clients '192.168.2.0/24, 10.10.1.15'
.EXAMPLE
  .\Set-OstrichSqlAccess.ps1 -Clients none
#>
[CmdletBinding()]
param(
  [Parameter(Mandatory)] [AllowEmptyString()] [string] $Clients,
  [int]    $PgPort = 5432,
  [string] $PgRoot = "$env:ProgramFiles\PostgreSQL\17",
  [string] $Database = 'ostrich'
)
$ErrorActionPreference = 'Stop'

$begin = '# BEGIN Ostrich remote SQL clients (managed by Set-OstrichSqlAccess.ps1; changes inside this block are replaced)'
$end = '# END Ostrich remote SQL clients'

# Parse and check the list before anything changes.
$items = @($Clients.Trim().Trim('"', "'") -split '[,;\s]+' | Where-Object { $_ -ne '' })
if ($items.Count -eq 1 -and $items[0] -eq 'none') { $items = @() }
$hbaAddrs = New-Object System.Collections.Generic.List[string]
$fwAddrs = New-Object System.Collections.Generic.List[string]
foreach ($i in $items) {
  if ($i -eq 'LocalSubnet') { $hbaAddrs.Add('samenet'); $fwAddrs.Add('LocalSubnet'); continue }
  $parts = $i -split '/'
  $ip = $null
  if ($parts.Count -gt 2 -or -not [System.Net.IPAddress]::TryParse($parts[0], [ref] $ip)) {
    throw "Not an IP address, subnet or LocalSubnet: '$i'"
  }
  $max = if ($ip.AddressFamily -eq 'InterNetworkV6') { 128 } else { 32 }
  $bits = $max
  if ($parts.Count -eq 2 -and (-not [int]::TryParse($parts[1], [ref] $bits) -or $bits -lt 0 -or $bits -gt $max)) {
    throw "Bad subnet length in '$i' (0 to $max)"
  }
  if ($bits -eq 0) { throw "'$i' would open the database to every address. List the site subnets instead." }
  $hbaAddrs.Add("$($ip.ToString())/$bits"); $fwAddrs.Add("$($ip.ToString())/$bits")
}
$canonical = ($fwAddrs | Select-Object -Unique) -join ','

$password = $env:OSTRICH_PG_PASSWORD
if ([string]::IsNullOrEmpty($password)) {
  $sec = Read-Host -AsSecureString 'PostgreSQL superuser (postgres) password'
  $password = [Runtime.InteropServices.Marshal]::PtrToStringBSTR([Runtime.InteropServices.Marshal]::SecureStringToBSTR($sec))
}
$oldPgPassword = $env:PGPASSWORD
$env:PGPASSWORD = $password

function Invoke-Psql([string] $Sql, [string] $Db = 'postgres') {
  $file = [IO.Path]::GetTempFileName()
  try {
    [IO.File]::WriteAllText($file, $Sql)
    $out = & "$PgRoot\bin\psql.exe" -h localhost -p $PgPort -U postgres -d $Db -v ON_ERROR_STOP=1 -X -q -t -A -f $file
    if ($LASTEXITCODE -ne 0) { throw "psql failed: $Sql" }
  } finally { Remove-Item $file -ErrorAction SilentlyContinue }
  return $out
}

try {
  # pg_hba.conf: drop the old block, add the new one at the end (earlier lines win, and the
  # default ones only cover this machine).
  $hba = Join-Path (Invoke-Psql 'SHOW data_directory') 'pg_hba.conf'
  $lines = [IO.File]::ReadAllLines($hba)
  $keep = New-Object System.Collections.Generic.List[string]
  $inside = $false
  foreach ($l in $lines) {
    if ($l -like '# BEGIN Ostrich remote SQL clients*') { $inside = $true; continue }
    if ($inside -and $l -like '# END Ostrich remote SQL clients*') { $inside = $false; continue }
    if (-not $inside) { $keep.Add($l) }
  }
  while ($keep.Count -gt 0 -and $keep[$keep.Count - 1].Trim() -eq '') { $keep.RemoveAt($keep.Count - 1) }
  if ($hbaAddrs.Count -gt 0) {
    $keep.Add(''); $keep.Add($begin)
    foreach ($a in ($hbaAddrs | Select-Object -Unique)) {
      $keep.Add(('host    {0,-15} {1,-18} {2,-23} scram-sha-256' -f $Database, '+ostrich_sql_login', $a))
    }
    $keep.Add($end)
  }
  Copy-Item $hba "$hba.ostrich-bak" -Force
  [IO.File]::WriteAllLines($hba, $keep.ToArray())

  # Listen on the network if PostgreSQL does not yet (the EDB installer default is '*').
  $listen = Invoke-Psql 'SHOW listen_addresses'
  $needRestart = $hbaAddrs.Count -gt 0 -and $listen -ne '*'
  if ($needRestart) { Invoke-Psql "ALTER SYSTEM SET listen_addresses = '*'" | Out-Null }

  $check = Invoke-Psql "SELECT count(*) FROM pg_hba_file_rules WHERE error IS NOT NULL"
  if ($check -ne '0') {
    Copy-Item "$hba.ostrich-bak" $hba -Force
    throw "pg_hba.conf would not load: $(Invoke-Psql 'SELECT line_number, error FROM pg_hba_file_rules WHERE error IS NOT NULL')"
  }
  if ($needRestart) {
    # Find PostgreSQL's service from the registry (WMI can be broken: "Provider load failure").
    $svcName = Get-ChildItem 'HKLM:\SYSTEM\CurrentControlSet\Services' -ErrorAction SilentlyContinue | ForEach-Object {
      $img = $_.GetValue('ImagePath'); if ($img -like '*pg_ctl*' -and $img -like "*$PgRoot*") { $_.PSChildName }
    } | Select-Object -First 1
    if (-not $svcName) { $svcName = (Get-Service -ErrorAction SilentlyContinue | Where-Object Name -like 'postgresql*' | Select-Object -First 1).Name }
    if (-not $svcName) { throw 'No PostgreSQL Windows service found to restart.' }
    Write-Host "Restarting $svcName so PostgreSQL listens on the network..."
    Restart-Service $svcName -Force
    foreach ($s in 'OstrichServer', 'OstrichBackup') {
      if (Get-Service $s -ErrorAction SilentlyContinue) { Start-Service $s -ErrorAction SilentlyContinue }
    }
    Start-Sleep -Seconds 3
  } else {
    Invoke-Psql 'SELECT pg_reload_conf()' | Out-Null
  }

  # Windows Firewall.
  # NetSecurity cmdlets first; netsh if their WMI provider fails ("Provider load failure").
  $fwName = "Ostrich SQL (TCP $PgPort)"
  $fwList = @($fwAddrs | Select-Object -Unique)
  try {
    Get-NetFirewallRule -Group 'Ostrich' -ErrorAction SilentlyContinue | Where-Object DisplayName -like 'Ostrich SQL*' | Remove-NetFirewallRule -ErrorAction Stop
    if ($fwList.Count -gt 0) {
      New-NetFirewallRule -DisplayName $fwName -Group 'Ostrich' -Direction Inbound -Protocol TCP -LocalPort $PgPort `
        -Action Allow -Profile Any -RemoteAddress $fwList -ErrorAction Stop `
        -Description 'Personal read-only Ostrich SQL logins (Ignition, Power BI, Python). Set by Set-OstrichSqlAccess.ps1.' | Out-Null
    }
  } catch {
    Write-Warning "Windows Firewall cmdlets failed ($($_.Exception.Message)); using netsh."
    & netsh.exe advfirewall firewall delete rule name="$fwName" | Out-Null
    if ($fwList.Count -gt 0) {
      & netsh.exe advfirewall firewall add rule name="$fwName" dir=in action=allow protocol=TCP localport=$PgPort profile=any remoteip=$(($fwList -join ',').ToLower()) | Out-Null
      if ($LASTEXITCODE -ne 0) { Write-Warning "Could not add firewall rule '$fwName'. Allow TCP $PgPort from $canonical in Windows Defender Firewall." }
    }
  }

  $json = ($canonical | ConvertTo-Json).Replace("'", "''")
  Invoke-Psql "UPDATE ostrich.instance_setting SET value = '$json'::jsonb, updated_at = now() WHERE key = 'sql.remote_clients'" $Database | Out-Null

  if ($canonical) { Write-Host "Remote SQL clients allowed from: $canonical (port $PgPort, personal SQL logins only)" }
  else { Write-Host 'Remote SQL access is off (only this machine can connect to PostgreSQL).' }
}
finally {
  $env:PGPASSWORD = $oldPgPassword
}
