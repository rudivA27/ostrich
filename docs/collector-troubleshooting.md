# Collector troubleshooting

When values from a collector stop arriving, work from the collector's computer outwards.
Nothing is lost while the server is unreachable: the collector keeps values in its
store-and-forward buffer (up to 20 GB) and sends them, oldest first, when the link is back.

## 1. On the collector's computer (from 0.3.1)

Start menu > Ostrich:

| Shortcut | Same as | Shows |
|---|---|---|
| Ostrich Collector status | `Ostrich.Collector.exe status --watch` | service state, server address, last server contact, last upload, failed attempts, buffer size/files/oldest value, dropped values, sources, last error and since when |
| Ostrich Collector connection test | `Ostrich.Collector.exe test` | step by step: address, DNS, ping, TCP port, `/health`, collector key and approval, buffer |
| Ostrich logs | `%ProgramData%\Ostrich\logs` | `collector-yyyyMMdd.log` (14 days) and setup logs |

The executable is in `C:\Program Files\Ostrich\collector\`. Run it from a command prompt
opened with *Run as administrator* if it says access is denied.

The service writes `%ProgramData%\Ostrich\collector\status.json` every 10 seconds. If
`status` says the file is OLD, the service is stopped or stuck: check it in `services.msc`.

## 2. What the test result means

| First failure | Cause | Fix |
|---|---|---|
| Cannot resolve name | DNS | Use the server IP in `%ProgramData%\Ostrich\collector.json`, then restart the service |
| TCP port: no answer | Firewall, wrong IP, server off | On the server: `ipconfig`, `Get-NetConnectionProfile`, `Get-NetFirewallRule -Group Ostrich`. On a *Public* network the web-port rule only allows the local subnet |
| TCP port: no answer on an `fe80::` address only | Name resolves to IPv6 link-local first (seen 2026-12-11); before 0.3.2 the collector timed out there and never tried IPv4 | 0.3.2 tries every address, IPv4 first. On older versions add `192.168.x.y  servername` to the hosts file |
| TCP port: connection refused | Ostrich Server service not running | `Get-Service OstrichServer, postgresql*` on the server |
| `/health` 503 | Database down | Start `postgresql-x64-17` on the server |
| Key unknown (401) | Collector deleted, key reset, or database restored | The collector enrols again by itself; approve it on the Collectors page |
| Waiting for approval (403) | New or re-enrolled collector | Approve it on the Collectors page |
| "already enrolled" (409) in status | The collector lost its key (reinstalled, or `ServerUrl` changed) but the old entry still has one | Collectors page: *Reset key* on the old entry, then approve |

## 3. On the Ostrich server

- Collectors page: state, last report ("silent for ..." when no report for 2 minutes), buffer size and
  oldest buffered value, last upload, failed uploads in a row, dropped values.
- Windows Event Log (Application, source *Ostrich Server*): from 0.3.1 the server logs a warning when it
  refuses a collector's key or a collector tries to enrol under a name that is already in use.
- `Invoke-RestMethod http://localhost:5080/health`
