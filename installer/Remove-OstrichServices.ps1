# Stops and removes the Ostrich Windows services and firewall rule. Run by the uninstaller.
# The database and %ProgramData%\Ostrich are kept: raw history is never deleted by uninstalling.
$ErrorActionPreference = 'Continue'
foreach ($s in 'OstrichServer', 'OstrichBackup', 'OstrichCollector') {
  if (Get-Service $s -ErrorAction SilentlyContinue) {
    Stop-Service $s -Force -ErrorAction SilentlyContinue
    & sc.exe delete $s | Out-Null
  }
}
Get-NetFirewallRule -Group 'Ostrich' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
exit 0
