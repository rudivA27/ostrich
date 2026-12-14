# Stops and removes the Ostrich Windows services and firewall rule. Run by the uninstaller.
# The database and %ProgramData%\Ostrich are kept: raw history is never deleted by uninstalling.
$ErrorActionPreference = 'Continue'
foreach ($s in 'OstrichServer', 'OstrichBackup', 'OstrichCollector') {
  if (Get-Service $s -ErrorAction SilentlyContinue) {
    Stop-Service $s -Force -ErrorAction SilentlyContinue
    & sc.exe delete $s | Out-Null
  }
}
try { Get-NetFirewallRule -Group 'Ostrich' -ErrorAction Stop | Remove-NetFirewallRule -ErrorAction SilentlyContinue } catch { }
# Rules added through netsh (when the firewall cmdlets' WMI provider failed) have no group.
$port = (Get-ItemProperty 'HKLM:\SOFTWARE\Ostrich' -ErrorAction SilentlyContinue).WebPort
if (-not $port) { $port = '5080' }
foreach ($n in "Ostrich Server (TCP $port)", "Ostrich Server (TCP $port), Public network, local subnet", 'Ostrich SQL (TCP 5432)') {
  & netsh.exe advfirewall firewall delete rule name="$n" 2>&1 | Out-Null
}
exit 0
