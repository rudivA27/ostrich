# Ostrich installer

`OstrichSetup-<version>.exe` installs Ostrich on Windows Server 2022, Windows Server 2025
or Windows 11 Pro (64-bit). It has two parts:

| Part | Where | What it installs |
| --- | --- | --- |
| Ostrich Server | The site server | PostgreSQL 17 (downloaded if not installed), TimescaleDB (bundled), the `ostrich` database, and the **Ostrich Server** service with the configuration web interface on port 5080 |
| Ostrich Collector | SCADA / OPC UA servers | The **Ostrich Collector** service (a host only until phase 1 adds OPC UA collection) |

## Installing

1. Run `OstrichSetup-<version>.exe` as an administrator.
2. Choose the parts. On the site server keep both ticked for a test install.
3. Enter the PostgreSQL superuser (`postgres`) password. If PostgreSQL 17 is not installed yet,
   this becomes its password and the installer downloads PostgreSQL from the URL shown, or uses an
   installer you downloaded from <https://www.postgresql.org/download/windows/>.
4. When it finishes, open <http://localhost:5080/> (or `http://<server>:5080/` from another PC on the
   network) and create the first administrator.

Logs: `%ProgramData%\Ostrich\logs`. Settings written by the installer (database connection, port):
`%ProgramData%\Ostrich\server.json`, readable only by administrators and SYSTEM.

Running the installer again upgrades or repairs: it keeps the database and settings and applies new
database migrations. Uninstalling removes the services and program files but keeps PostgreSQL, the
database (all history) and `%ProgramData%\Ostrich`.

Unattended install:

```
OstrichSetup-0.1.0.exe /S /PGPASSWORD=<postgres password> [/PGINSTALLER=<url or path>] [/PGROOT=<dir>] [/WEBPORT=5080] [/COLLECTORONLY]
```

## Building

On Linux (or WSL) with the .NET 10 SDK and NSIS 3 (`apt install nsis`):

```bash
installer/build-installer.sh      # -> artifacts/OstrichSetup-<version>.exe
```

CI (`.github/workflows/installer.yml`) builds it on every push, installs it unattended on a
Windows Server 2025 runner, checks the web interface answers, re-installs and uninstalls. Pushing a
`v*` tag publishes the installer as a GitHub release.

The NSIS `.exe` is for testing. The plan's signed WiX MSI packages replace it before site rollout.
