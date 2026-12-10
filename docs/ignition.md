# Ignition: charts and reports from Ostrich

Ignition reads Ostrich through a PostgreSQL database connection with a personal, read-only SQL
login. This is the fastest way for large retrievals: rows go straight from PostgreSQL to the
Ignition gateway, with no JSON in between. (For a quick chart without a database connection, the
REST API also works: `clients/ignition/ostrich.py`, functions `interpolated` and `history`.)

## 1. Allow the Ignition gateway to connect (once per site)

PostgreSQL accepts only local connections until an administrator allows other PCs. On the
Ostrich server, run the installer again (upgrade) and fill in **SQL clients on other PCs** on the
Database page with the Ignition gateway's address or subnet, e.g. `192.168.2.20` or
`192.168.2.0/24`. Unattended:

```
OstrichSetup.exe /S /PGPASSWORD=... /SQLCLIENTS="192.168.2.0/24,10.10.1.15"
```

(Quote the value: it contains slashes. `/SQLCLIENTS=none` turns it off again.) Or, as
administrator, without reinstalling:

```powershell
& "C:\Program Files\Ostrich\setup\Set-OstrichSqlAccess.ps1" -Clients '192.168.2.0/24'
```

This adds a Windows Firewall rule for TCP 5432 from those addresses, and a `pg_hba.conf` entry
that lets **only personal SQL logins** (group `ostrich_sql_login`) into the `ostrich` database
from them, with scram-sha-256 passwords. The server's own login, the backup login and `postgres`
stay local-only. The Account page shows the allowed addresses.

## 2. Create a SQL login for Ignition

Create an Ostrich user for the Ignition gateway (e.g. `ignition`, role **Analyst**), sign in as
that user, and on the **Account** page set a database password under *SQL, Python and Power BI
access*. The login name is the user name in lower case. It is read-only and can only see what an
Analyst sees.

## 3. Database connection in Ignition

Gateway web page > **Config > Databases > Connections > Create new Database Connection**:

| Setting | Value |
|---|---|
| JDBC driver | PostgreSQL (built in) |
| Name | `Ostrich` |
| Connect URL | `jdbc:postgresql://192.168.2.57:5432/ostrich` |
| Username / Password | the SQL login from step 2 |
| Extra connection properties | `ApplicationName=Ignition;` |

Status should show *Valid*. Keep the Ignition tag historian pointed at its own database; this
connection is for reading Ostrich only.

## 4. Named Queries

Designer > Project Browser > **Data > Named Queries**, folder `Ostrich`. For each: Database
connection `Ostrich`, query type **Query**, parameters as listed (type *Value*). Tag names are
Ostrich tag names (or old names/aliases). To find one, open
`http://<ostrich-server>:5080/api/v1/tags?filter=*ACTotals*` while signed in to Ostrich.

**Ostrich/Interpolated**: one value per step, the best choice for trend charts (evenly spaced,
fills the whole range, gaps where quality is bad). Parameters: `tag` String, `startDate`
DateTime, `endDate` DateTime, `stepSeconds` Int4.

```sql
SELECT ts AS t_stamp, CASE WHEN good THEN value END AS value
FROM ostrich.interpolated(ARRAY[:tag], :startDate, :endDate, make_interval(secs => :stepSeconds))
```

**Ostrich/History**: the stored (raw, lossless) values. Parameters: `tag` String, `startDate`,
`endDate` DateTime.

```sql
SELECT ts AS t_stamp, value
FROM ostrich.history(ARRAY[:tag], :startDate, :endDate)
WHERE quality_class = 'Good'
```

**Ostrich/InterpolatedMany**: several tags in one query. Parameters: `tags` String (comma
separated), `startDate`, `endDate` DateTime, `stepSeconds` Int4. Returns long rows
(`tag, t_stamp, value`); `ostrich.pivot(value)` (project library, below) turns them into one
column per tag for a chart.

```sql
SELECT tag, ts AS t_stamp, CASE WHEN good THEN value END AS value
FROM ostrich.interpolated(string_to_array(regexp_replace(:tags, '\s*,\s*', ',', 'g'), ','),
                          :startDate, :endDate, make_interval(secs => :stepSeconds))
```

**Ostrich/Aggregate**: time-weighted average, min, max and total per interval, for long ranges
(days to a year). Uses stored hourly rollups, so a year of 1 h buckets is fast. Parameters:
`tag` String, `startDate`, `endDate` DateTime, `interval` String (`15 minutes`, `1 hour`, `1 day`).

```sql
SELECT bucket AS t_stamp, avg, min, max, total
FROM ostrich.aggregate(ARRAY[:tag], :startDate, :endDate, CAST(:interval AS interval))
```

**Ostrich/DailyReport**: reported daily values (corrections applied, production day). Parameters:
`tag` String, `startDate`, `endDate` DateTime.

```sql
SELECT bucket AS t_stamp, avg, min, max, total, is_edited
FROM ostrich.report(ARRAY[:tag], :startDate, :endDate, '1d', 'reported')
```

Rough sizes: 4 hours at 10 s = 1,441 rows; 24 hours at 60 s = 1,441 rows; a year of daily
rows = 365. Pick a step that gives about one point per screen pixel or fewer.

## 5. Project library script

Designer > **Scripting > Project Library** > new script `ostrich`, paste
`clients/ignition/ostrich.py`. Only `pivot` is needed for the database route.

## 6. Perspective Time Series Chart

Last 4 hours of one tag, refreshed every minute:

1. Add a **Time Series Chart**. Select `props.series[0].data` > **Bind** > **Query**, Named Query
   `Ostrich/Interpolated`, return format *Dataset*. Parameters:
   - `tag`: `"DarnerPowerTag_Providers.AmcourtPower.ACLoad.ACTotals.Power"`
   - `startDate`: expression `addHours(now(60000), -4)`
   - `endDate`: expression `now(60000)`
   - `stepSeconds`: `10`
   Polling: off (the `now(60000)` expressions already refresh it every minute).
2. Under `props.series[0]` set `name` to e.g. `power`. In `props.plots[0].trends[0].pens[0]`
   set `data.source` = `power`, `data.x` = `t_stamp`, `data.y` = `value`.

Several tags: bind to `Ostrich/InterpolatedMany` instead, add a **Script transform**
`return ostrich.pivot(value)`, and add one pen per tag with `data.y` = the tag name.

## 7. Vision

**Easy Chart, database pens** (no named query needed). Use the view `v_trend`
(`tag, t_stamp, value, good`, one row per stored value):

1. Easy Chart > Customizer > **Database Pens** > Add.
2. Datasource `Ostrich`, Table `v_trend` (type it if the list does not show views), Time column
   `t_stamp`, Value column `value`, Where clause
   `tag = 'DarnerPowerTag_Providers.AmcourtPower.ACLoad.ACTotals.Power'`.
3. Chart mode *Realtime*, range 4 hours (or *Historical* with the date range component).

Easy Chart reads raw values, which is right for a few hours; for weeks or months use a
**Chart** (classic) or **Time Series Chart** component with `Ostrich/Aggregate` instead.

**Chart (classic) or Vision Time Series Chart with a named query**: bind the `Data` property
with a **Named Query** binding to `Ostrich/Interpolated` and the same parameters as above
(`startDate` = `addHours(now(60000), -4)`, `endDate` = `now(60000)`).
