# Ostrich industrial historian

Ostrich captures process data from SCADA and OPC UA servers and makes it available
for production and management reporting. It is installed as a product at each site:
collectors run on the SCADA or OPC UA servers, and the database and configuration
software run on a Windows server supplied for the site.

Architecture and plan: [Ostrich historian: architecture and implementation plan](https://claude.ai/artifact/Fsg3r2LCPjfwPGKKbhxhVR)

## Status

Phase 0 (foundations). See [docs/phase-0.md](docs/phase-0.md).

## Layout

| Path | What it is |
| --- | --- |
| `db/migrations/` | Numbered SQL migrations: schema, raw-data protection, compression, roles |
| `src/Ostrich.Migrator` | `ostrich-migrate`: applies the migrations |
| `src/Ostrich.Core` | Shared types (tag values, OPC UA status codes) |
| `src/Ostrich.Collector` | Collector Windows service (host only in phase 0) |
| `src/Ostrich.Server` | Server Windows service: API and admin back end (host only in phase 0) |
| `tools/Ostrich.LoadGen` | `ostrich-loadgen`: 40,000-tag load generator and database benchmark |
| `clients/python` | `ostrich-py` Python client |
| `scripts/windows/` | Dev server setup and load-test scripts for Windows |
| `scripts/dev/` | Optional Docker stack (TimescaleDB + OPC UA simulator) for Linux/macOS developers |
| `tests/` | Unit tests and database integration tests |

## Supported platforms

Windows Server 2022, Windows Server 2025 and Windows 11 Pro (64-bit), for both the
Ostrich server and the collectors. Database: PostgreSQL 17 with TimescaleDB.

## Getting started on Windows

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
```
