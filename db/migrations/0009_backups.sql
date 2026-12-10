-- 0009: backups. The Ostrich Backup service (a Windows service on the site server) takes
-- PostgreSQL 17 full and incremental base backups and ships the archived write-ahead log to an
-- external drive or NAS. Its settings live here; it reports what it did here.

INSERT INTO ostrich.instance_setting (key, value, description) VALUES
  ('backup.enabled',      'false',      'Take scheduled backups'),
  ('backup.target',       '""',         'Backup folder: a drive (E:\OstrichBackup) or a network share (\\nas\backup\ostrich)'),
  ('backup.full_day',     '"Sunday"',   'Day of the week for the full backup'),
  ('backup.time',         '"01:00"',    'Local time of the daily backup'),
  ('backup.keep_weeks',   '4',          'Weeks of full backups (with their incrementals and WAL) to keep'),
  ('backup.test_restore', 'true',       'Restore the latest backup into a temporary database every month to prove it works'),
  ('backup.share_user',   '""',         'User name for the network share (blank = the computer account)'),
  ('backup.spool_limit_gb', '20',       'Write-ahead log kept on the server while the backup folder is unreachable')
ON CONFLICT (key) DO NOTHING;

-- The share password is stored encrypted for this machine (Windows DPAPI), in its own table so
-- it never shows in settings lists or the audit log.
CREATE TABLE ostrich.backup_secret (
  key        text PRIMARY KEY,
  value      bytea NOT NULL,
  updated_at timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE ostrich.backup_run (
  run_id      bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  kind        text NOT NULL CHECK (kind IN ('full', 'incremental', 'config', 'test_restore', 'prune')),
  status      text NOT NULL DEFAULT 'running' CHECK (status IN ('running', 'ok', 'failed')),
  label       text,                 -- folder name of the backup, e.g. 20261210-010000-F
  parent      text,                 -- incremental: the backup it builds on
  started_at  timestamptz NOT NULL DEFAULT now(),
  finished_at timestamptz,
  bytes       bigint,
  start_wal   text,                 -- first WAL segment the backup needs
  verified    boolean,
  requested_by text,
  message     text
);
CREATE INDEX backup_run_kind_idx ON ostrich.backup_run (kind, run_id DESC);

-- "Back up now" and "Test restore now" from the web interface.
CREATE TABLE ostrich.backup_request (
  request_id   bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  kind         text NOT NULL CHECK (kind IN ('full', 'incremental', 'test_restore')),
  requested_by text NOT NULL,
  requested_at timestamptz NOT NULL DEFAULT now(),
  taken_at     timestamptz
);

-- Live state of the backup service and WAL shipping (one row).
CREATE TABLE ostrich.backup_state (
  id                 boolean PRIMARY KEY DEFAULT true CHECK (id),
  heartbeat_at       timestamptz,
  service_version    text,
  host               text,
  target_ok          boolean,
  target_message     text,
  target_free_bytes  bigint,
  target_total_bytes bigint,
  wal_last_shipped   text,
  wal_shipped_at     timestamptz,
  wal_spool_files    integer,
  wal_spool_bytes    bigint,
  wal_chain_broken_at timestamptz,   -- WAL had to be dropped (spool full): next backup is a full one
  archiver_failed    bigint,
  archiver_last_failed_wal text
);
INSERT INTO ostrich.backup_state DEFAULT VALUES;

CREATE TRIGGER backup_request_audit AFTER INSERT ON ostrich.backup_request
  FOR EACH ROW EXECUTE FUNCTION ostrich.audit_trigger('kind');

REVOKE ALL ON ostrich.backup_secret FROM ostrich_viewer;
GRANT SELECT, INSERT, UPDATE, DELETE ON ostrich.backup_secret TO ostrich_admin;
GRANT SELECT ON ostrich.backup_run, ostrich.backup_state, ostrich.backup_request TO ostrich_viewer;
GRANT INSERT ON ostrich.backup_request TO ostrich_admin;
-- The backup service connects as the server's login (ostrich_service).
GRANT INSERT, UPDATE ON ostrich.backup_run, ostrich.backup_state TO ostrich_service;
GRANT UPDATE (taken_at) ON ostrich.backup_request TO ostrich_service;
