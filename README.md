# Ostrich industrial historian

Ostrich captures process data from SCADA and OPC UA servers and makes it available
for production and management reporting. It is installed as a product at each site:
collectors run on the SCADA or OPC UA servers, and the database and configuration
software run on a Windows server supplied for the site.

Architecture and plan: [Ostrich historian: architecture and implementation plan](https://claude.ai/artifact/Fsg3r2LCPjfwPGKKbhxhVR)

## Status

Phase 2 (rollups, reports, API and backups). See [docs/phase-2.md](docs/phase-2.md),
[docs/backup-and-restore.md](docs/backup-and-restore.md), [docs/phase-1.md](docs/phase-1.md) and
[docs/phase-0.md](docs/phase-0.md).

## Layout

| Path | What it is |
| --- | --- |
| `db/migrations/` | Numbered SQL migrations: schema, raw-data protection, compression, roles |
| `src/Ostrich.Migrator` | `ostrich-migrate`: applies the migrations |
| `src/Ostrich.Core` | Shared types (tag values, OPC UA status codes) |
| `src/Ostrich.Collector` | Collector Windows service: OPC UA client, filtering, store-and-forward |
| `src/Ostrich.Server` | Server Windows service: configuration web interface (users and roles, collectors, OPC UA sources, tags, deadbands, settings, audit log), collector API, rollup job, reports, corrections, REST API `/api/v1` |
| `src/Ostrich.Backup` | `ostrich-backup`: backup Windows service and WAL archive/restore commands |
| `tools/Ostrich.LoadGen` | `ostrich-loadgen`: 40,000-tag load generator and database benchmark |
| `clients/python` | `ostrich-py` Python client |
| `installer/` | Windows installer (`OstrichSetup.exe`), see [installer/README.md](installer/README.md) |
| `scripts/windows/` | Dev server setup and load-test scripts for Windows |
| `scripts/dev/` | Optional Docker stack (TimescaleDB + OPC UA simulator) for Linux/macOS developers |
| `tests/` | Unit tests and database integration tests |

## Supported platforms

Windows Server 2022, Windows Server 2025 and Windows 11 Pro (64-bit), for both the
Ostrich server and the collectors. Database: PostgreSQL 17 with TimescaleDB.

## Installing for testing

Download `OstrichSetup-<version>.exe` from the latest GitHub release or the Installer workflow's
artifacts, run it as an administrator and open <http://localhost:5080/>. Details:
[installer/README.md](installer/README.md).

## Running the configuration interface from source

```bash
docker compose -f scripts/dev/docker-compose.yml up -d timescaledb   # or any PostgreSQL 17 + TimescaleDB
dotnet run --project src/Ostrich.Migrator -- --create-database --connection "Host=localhost;Username=postgres;Password=dev;Database=ostrich"
dotnet run --project src/Ostrich.Server   # http://localhost:5080, uses appsettings.Development.json
```

## Getting started on Windows (developer server)

From an elevated PowerShell prompt, with the .NET 10 SDK installed:

```powershell
# PostgreSQL 17 + TimescaleDB + Ostrich schema
.\scripts\windows\Install-OstrichDevServer.ps1 `
  -PostgresInstallerUrl <EDB PostgreSQL 17 Windows x64 installer URL> `
  -SuperuserPassword (Read-Host -AsSecureString)

# 72-hour, 40,000-tag load test
.\scripts\windows\Start-OstrichLoadTest.ps1 -Password (Read-Host -AsSecureString)
```

## Running the tests

```bash
dotnet test tests/Ostrich.Core.Tests
# Database tests need a PostgreSQL server with TimescaleDB:
OSTRICH_TEST_SERVER="Host=localhost;Username=postgres;Password=dev" dotnet test tests/Ostrich.Db.Tests
# Backup tests also need the server's PostgreSQL 17 bin folder on the same machine:
#   OSTRICH_TEST_PGBIN="C:\Program Files\PostgreSQL\17\bin"
```
