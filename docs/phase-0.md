# Phase 0: Foundations

Goal: a working repository, database schema and load-test tooling, and proof that
TimescaleDB on Windows Server handles 40,000 tags.

**Gate:** plan approved; the 72-hour Windows load test passes. If it fails, the
fallback is a Linux VM under Hyper-V on the same Windows server.

## Deliverables

- [x] Solution structure: collector and server hosts (Windows services), migrator, load generator, tests
- [x] Schema: instance settings, collectors, sources, signal types with default deadbands, tags, effective filter view, audit log
- [x] Raw value hypertables, read-only after insert (UPDATE, DELETE and TRUNCATE blocked), lossless compression after 1 day
- [x] Group roles: collector, viewer, analyst, rollup editor, engineer, admin, service
- [x] Database tests: protection, replay de-duplication, bit-exact compression, late data into compressed chunks, inherited filter settings, audit
- [x] Load generator: 40,000 tags (75% analogue, 5% counters, 20% digital), binary COPY + ON CONFLICT DO NOTHING (the collector's write path), metrics CSV and pass/fail summary
- [x] Windows scripts: install PostgreSQL 17 + TimescaleDB + schema; run the load test with system info captured
- [x] CI: Windows Server 2022 and 2025 runners install TimescaleDB with the script, run database tests and a 2-minute load test
- [x] Python client: tag lookup and raw history as pandas DataFrames
- [ ] 72-hour load test on a Windows Server machine representative of a site server

## Load test pass criteria

- Average rate at least 99% of target (about 32,000 rows/s unfiltered for 40,000 tags)
- Write lag never above 30 seconds
- No failed batches

## Results so far

| Date | Machine | Duration | Rate (rows/s) | Max lag | Compression | Result |
| --- | --- | --- | --- | --- | --- | --- |
| 2026-12-09 | Linux container, 4 vCPU, TimescaleDB 2.32.2 / PG 17 (development check, not the gate) | 3 min | 31,955 (target 32,013) | 0.4 s | 14.5x (651 MB to 45 MB) | Pass |
| 2026-12-10 | GitHub Actions Windows Server 2022, 4 vCPU, PostgreSQL 17 + TimescaleDB 2.32.2 (CI smoke test) | 2 min | 31,978 | 0.2 s | n/a | Pass |
| 2026-12-10 | GitHub Actions Windows Server 2025, 4 vCPU, PostgreSQL 17.12 + TimescaleDB 2.32.2 (CI smoke test) | 2 min | 31,968 | 0.3 s | n/a | Pass |
| 2026-12-10 | Windows 11 Pro build 26300, VMware VM, 8 vCPU, 16 GB RAM, PostgreSQL 17.12 + TimescaleDB 2.32.2 (functional check: 1,000 tags; disk too small for load) | 3 min | 800 (target 800) | 0.1 s | n/a | Pass |

Windows 11 Pro functional check (2026-12-10): install script, 8 database tests, 11 unit tests, load generator, server /health and collector host all passed. The 72-hour, 40,000-tag gate still needs a machine with at least 400 GB free disk.
