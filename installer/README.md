# Ostrich installer

`OstrichSetup-<version>.exe` installs Ostrich on Windows Server 2022, Windows Server 2025
or Windows 11 Pro (64-bit). It has two parts:

| Part | Where | What it installs |
| --- | --- | --- |
| Ostrich Server | The site server | PostgreSQL 17 (downloaded if not installed), TimescaleDB (bundled), the `ostrich` database, and the **Ostrich Server** service with the configuration web interface on port 5080 |
| Ostrich Collector | SCADA / OPC UA servers | The **Ostrich Collector** service: OPC UA collection with filtering and store-and-forward |
| OPC UA test server (optional, off by default) | Any test PC | A simulated plant on `opc.tcp://localhost:4841`, started from the Start menu, for trying Ostrich without a SCADA |

## Installing

1. Run `OstrichSetup-<version>.exe` as an administrator.
2. Choose the parts. On the site server keep both ticked for a test install.
3. Enter the PostgreSQL superuser (`postgres`) password. If PostgreSQL 17 is not installed yet,
   this becomes its password and the installer downloads PostgreSQL from the URL shown, or uses an
   installer you downloaded from <https://www.postgresql.org/download/windows/>.
4. For a collector-only install (on a SCADA server), enter the address of the Ostrich Server, e.g.
   `http://site-server:5080/`. It is saved in `%ProgramData%\Ostrich\collector.json`.
5. When it finishes, open <http://localhost:5080/> (or `http://<server>:5080/` from another PC on the
   network) and create the first administrator. Then approve the collector on the **Collectors**
   page, add a data source, and use **Browse and add tags**. See `docs/phase-1.md`.

Firewall: the installer opens the web port (5080) for Domain and Private networks, and for the
local subnet only on Public networks. Collectors on another subnet behind a Public network need the
rule widened, or the server's network set to Private.

Broken WMI: on some machines Windows' WMI/CIM providers fail with "Provider load failure" (seen on a
Windows 10 1809 workstation, which is not a supported OS). From 0.3.3 setup does not depend on
them: the OS name and memory come from the registry or .NET, the PostgreSQL service account from
the registry, firewall rules fall back to `netsh` (rules made that way have no "Ostrich" group), and
the network-category report is skipped. A setup that stopped part-way can simply be run again.
To repair WMI itself: `winmgmt /verifyrepository`, then restart the computer.

Logs: `%ProgramData%\Ostrich\logs`. Settings written by the installer (database connection, port):
`%ProgramData%\Ostrich\server.json`, readable only by administrators and SYSTEM.

Running the installer again upgrades or repairs: it keeps the database and settings and applies new
database migrations. Uninstalling removes the services and program files but keeps PostgreSQL, the
database (all history) and `%ProgramData%\Ostrich`.

Unattended install:

```
OstrichSetup-0.2.0.exe /S /PGPASSWORD=<postgres password> [/PGINSTALLER=<url or path>] [/PGROOT=<dir>] [/WEBPORT=5080] [/SIMULATOR]
OstrichSetup-0.2.0.exe /S /COLLECTORONLY /SERVERURL=http://site-server:5080/
```

## Building

On Linux (or WSL) with the .NET 10 SDK and NSIS 3 (`apt install nsis`):

```bash
installer/build-installer.sh      # -> artifacts/OstrichSetup-<version>.exe
```

CI (`.github/workflows/installer.yml`) builds it on every push, installs it unattended on a
Windows Server 2025 runner, checks the web interface answers, collects three tags from the OPC UA
test server through the installed collector, re-installs and uninstalls. Pushing a
`v*` tag publishes the installer as a GitHub release.

The NSIS `.exe` is for testing. The plan's signed WiX MSI packages replace it before site rollout.
