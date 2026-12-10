# Phase 2: rollups, reports, API and backups

Goal: production and management reporting (hourly, daily, year to date) from stored rollups,
with audited corrections, easy SQL / Python / Power BI access, and automatic backups to an
external drive or NAS. Raw values are never changed, replaced or deleted.

## Deliverables

- [x] Rollups at three levels, stored separately from raw data: 1 minute, hourly and daily
  (`ostrich.calc_1m`, `calc_1h`, `calc_1d`). Each row holds time-weighted average, min, max,
  first, last, count, good seconds, integral, counter delta and total.
- [x] Own time-weighted SQL (no Timescale Toolkit on Windows): linear interpolation for analogue
  tags, stepped for booleans, step and setpoint tags, only Good quality counts, values held
  until the next one (a stopped tag goes stale after 2 x heartbeat + 1 min).
- [x] Totals: counters use the delta with resets treated as a restart from zero; rate tags
  (unit `t/h`, `m3/min`, `kg/s`, ... or the tag's *rate is per* setting) are integrated.
- [x] Production day: daily buckets follow the site time zone and production day start
  (Settings). Changing either recalculates the daily (and if needed hourly) rollups.
- [x] Rollup job inside the Ostrich Server: catches up from the first stored value, then keeps
  each level current (1 min within ~30 s, hourly within ~2 min, daily within ~5 min). Late or
  back-filled values (store-and-forward) mark the affected hours and days for recalculation.
- [x] Corrections: hourly and daily average / min / max / total can be corrected by users with
  the *Rollup editor* role. Every correction is a new, append-only version with who, when and a
  reason; *revert* returns to the calculated value. Corrections survive recalculation. If the
  calculated value changes under a correction, it is listed for review (keep or use calculated).
  No month locking.
- [x] Reported values = calculated value overridden by the latest correction (`ostrich.report_1h`,
  `report_1d`). A daily total includes hourly total corrections unless the day itself is corrected.
- [x] Reports page: year to date, month and day views per tag with bar chart, summary and
  detail table, correction dialog with version history, CSV export.
- [x] Rollups and corrections page: rollup job status, review list, correction history (CSV),
  engineers can request a recalculation for tags and a period.
- [x] Calculated tags (custom rollups): hourly and daily values from a formula over other tags'
  reported rollups, e.g. `[Line1.Tonnes] + [Line2.Tonnes]` or `[Mill.kWh] / [Mill.Tonnes]`. Engineers
  create and change them on the *Calculated tags* page (try a formula on the last 14 days first).
  Every change is an append-only version with who, when, why and from when it applies (all
  history, or from a date so earlier values keep the old formula). They follow corrections and
  late data of their inputs, can read other calculated tags, and can be corrected themselves.
- [x] SQL functions for everyone with a SQL login: `history`, `interpolated`, `snapshot`,
  `aggregate`, `totalise`, `report` (see below). Read-only SQL logins per user (Account page),
  following the user's roles; disabled automatically when the user is disabled.
- [x] REST API `/api/v1` with API keys (Administrator > API keys) or the browser session:
  `tags`, `history`, `interpolated`, `snapshot`, `aggregate`, `totalise`, `report`, `edits`
  (GET; POST needs a Rollup editor key), `status`. OpenAPI at `/api/v1/openapi.json`.
- [x] Python client `ostrich-py` 0.3.0: `interpolated`, `snapshot`, `aggregate`, `report`,
  `totalise`, `edits`, returning pandas DataFrames.
- [x] Backups: Ostrich Backup service, see [backup-and-restore.md](backup-and-restore.md).
- [x] Home page warnings: backups off / failing / stale, WAL spool growing, rollups behind,
  corrections waiting for review.
- [x] Installer 0.3.0 installs and configures the backup service and WAL archiving; CI takes a
  full backup, ships WAL and runs a test restore on Windows Server 2025.

## SQL quick reference

Tag names (or aliases) are passed as text arrays. Times are `timestamptz`.

```sql
-- stored values
SELECT * FROM ostrich.history(ARRAY['L1.Flow'], now() - interval '1 hour', now());
-- value at regular times (interpolated or stepped)
SELECT * FROM ostrich.interpolated(ARRAY['L1.Flow'], now() - interval '1 hour', now(), interval '1 minute');
-- latest value
SELECT * FROM ostrich.snapshot(ARRAY['L1.Flow', 'L1.Running']);
-- time-weighted average/min/max/total per interval (uses rollups for whole hours)
SELECT * FROM ostrich.aggregate(ARRAY['L1.Flow'], '2026-12-01', '2026-12-10', interval '1 day');
-- totals over a period
SELECT ostrich.totalise('L1.Flow', date_trunc('year', now()), now());
-- reported hourly/daily rows with corrections applied (layer 'reported' or 'calculated')
SELECT * FROM ostrich.report(ARRAY['L1.Flow'], '2026-01-01', now(), '1d', 'reported');
```

Views for BI tools: `ostrich.v_report_1h`, `v_report_1d`, `v_agg_1m`, `v_agg_1h`, `v_agg_1d`,
`v_rollup_edit` (tag names and local times included).

## Calculated tags

Formula syntax: tags in square brackets, `[Line1.Tonnes]` (its total if it is a counter or a rate,
otherwise its time-weighted average) or with a field: `[Kiln.Temp].max` (`.total .avg .min .max
.first .last`). Operators `+ - * / ^`, brackets, comparisons, `and`, `or`, `not`; `hours` = length
of the hour or day; functions `abs`, `sqrt`, `round(x, n)`, `min(...)`, `max(...)`,
`if(cond, a, b)`, `nz(x[, default])`. A missing input or a division by zero leaves the bucket empty.

*Result is a total* (tonnes, kWh): months and the year add up the days. *Result is a value*
(kWh/t, %): each hour and day is worked out from that period's inputs, and months and the year
from the inputs' totals, so a ratio is never an average of daily ratios.

Formulas are parsed by the Ostrich server; formula text never reaches SQL. History is in
`ostrich.tag_formula` / `ostrich.v_tag_formula` (append-only).

## Power BI / Excel

Account page > *SQL, Python and Power BI access*: set a SQL password, then in Power BI choose
*Get data > PostgreSQL database*, server `<server>:5432`, database `ostrich`, and pick the
`v_report_1d` / `v_report_1h` views. The login is read-only. From another PC, the address must be allowed first (see below).

## Notes and known limits

- Rollups cover numeric tags (double, long, bool). String tags have no rollups.
- Calculated tags exist at hourly and daily level (no raw values, no 1-minute rollups, nothing on the Trend page).
- Corrections are on hourly and daily rows. 1-minute rollups are calculated only.
- Time zones with a non-whole-hour offset (e.g. India) compute days from raw data, which is slower.
- API and web interface are plain HTTP on the site network in this phase.

## Remote SQL clients and Ignition

Personal SQL logins can connect from other PCs once an administrator lists those addresses
(installer *SQL clients on other PCs*, `/SQLCLIENTS="192.168.2.0/24"`, or
`setup\Set-OstrichSqlAccess.ps1`). Only the `ostrich_sql_login` group gets in from the network.
Ignition setup, named queries and chart bindings: [ignition.md](ignition.md).
