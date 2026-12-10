# Backup and restore

The **Ostrich Backup** Windows service (installed with the server) protects the whole
PostgreSQL database: raw values, rollups, corrections, configuration and users.

## How it works

- **Full backup** once a week (default Sunday 01:00) and an **incremental backup** every other
  night, with PostgreSQL 17 `pg_basebackup` (incremental backups use WAL summaries). Each backup
  is checked with `pg_verifybackup`.
- **Write-ahead log (WAL) archiving**: PostgreSQL hands every finished WAL file to
  `ostrich-backup archive-wal`, which puts it in a local spool (`%ProgramData%\Ostrich\wal-spool`).
  The service compresses and copies it to the backup folder within about a minute. This allows
  restoring to any moment, not only to the last night.
- If the backup folder is unreachable, WAL waits in the spool (default limit 20 GB). If the limit
  is reached, WAL is dropped rather than filling the server's disk, and the next backup is
  automatically a full one. Data collection never stops because of backups.
- A **configuration export** (tags, sources, settings as JSON) is written with each backup.
- **Test restore** once a month (and on demand): the newest backup is rebuilt in a temporary
  folder, started as a second PostgreSQL on port 55432, WAL replayed, the Ostrich tables checked,
  then everything is removed. Needs free disk on the server about the size of the database.
- **Retention**: full backups (with their incrementals and WAL) older than *keep weeks* are deleted.

## Setting it up

Administrator > **Backups**:

1. Backup folder: a second disk (`E:\OstrichBackup`) or a network share
   (`\\nas\backup\ostrich`). Not the system drive.
2. For a share, enter a user name and password with write access (the password is encrypted for
   this computer), or leave it blank to use the computer account.
3. Tick *Take scheduled backups*, choose the day and time, save, then **Back up now**.

The page shows the last backups, WAL shipping, the target's free space and any problem. The Home
page warns when backups are off, failing or older than 26 hours.

Folder layout in the target:

```
base\20261213-010000-F\      full backup (PostgreSQL data folder + backup_manifest)
base\20261214-010000-I\      incremental, built on the previous backup
wal\000000010000000A0000003F.gz
config\20261214-010000.json
```

## Restoring the server

Use this after losing the database or to go back to a point in time. From an elevated prompt on
the (new or repaired) Ostrich server, with Ostrich and PostgreSQL 17 + TimescaleDB installed:

```powershell
Stop-Service OstrichServer, OstrichBackup
Stop-Service postgresql-x64-17
# keep the old data folder aside (or start from an empty one on a new server)
Rename-Item 'C:\Program Files\PostgreSQL\17\data' data-old
& 'C:\Program Files\Ostrich\backup\ostrich-backup.exe' list E:\OstrichBackup
# newest state:
& 'C:\Program Files\Ostrich\backup\ostrich-backup.exe' restore E:\OstrichBackup 'C:\Program Files\PostgreSQL\17\data'
# or a point in time (local time):
#   ... restore E:\OstrichBackup 'C:\Program Files\PostgreSQL\17\data' --time "2026-12-10 08:00"
icacls 'C:\Program Files\PostgreSQL\17\data' /grant 'NT AUTHORITY\NetworkService:(OI)(CI)F' /T
Start-Service postgresql-x64-17      # replays WAL from the backup folder, then opens
```

Recovery can take a while for a big archive; follow it in `data\log`. When the database is up:

1. Run `OstrichSetup.exe` again (it switches WAL archiving back on, which a restore turns off so
   the restored copy cannot overwrite the original archive) and start the Ostrich services.
2. Backups > **Back up now** to start a new chain.
3. Collectors resend anything they buffered while the server was down; values that were already
   stored are ignored.

## Command line

```
ostrich-backup backup full|incremental <backup folder>
ostrich-backup list <backup folder>
ostrich-backup restore <backup folder> <new data folder> [--time "yyyy-MM-dd HH:mm"] [--backup <label>]
ostrich-backup test-restore <backup folder> [database]
ostrich-backup ship-wal <backup folder>
```

Settings for the service are in `%ProgramData%\Ostrich\backup.json` (PostgreSQL bin folder,
replication login, test-restore folder and port), written by the installer.

## Not in this phase

Cloud copies (planned), a standby server (phase 4).
