-- 0001: extension, schema and group roles.
-- Roles are cluster-wide, so they are created only if missing.
CREATE EXTENSION IF NOT EXISTS timescaledb;

CREATE SCHEMA IF NOT EXISTS ostrich;

DO $$
DECLARE r text;
BEGIN
  FOREACH r IN ARRAY ARRAY[
    'ostrich_collector',      -- collectors: insert raw values, read their config
    'ostrich_viewer',         -- dashboards and reports
    'ostrich_analyst',        -- read-only SQL and Python access
    'ostrich_rollup_editor',  -- rollup corrections (phase 2)
    'ostrich_engineer',       -- tags, filters, sources, rollup definitions
    'ostrich_admin',          -- users, roles, settings
    'ostrich_service'         -- the Ostrich server's own services
  ] LOOP
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = r) THEN
      EXECUTE format('CREATE ROLE %I NOLOGIN', r);
    END IF;
  END LOOP;
END $$;

-- Role hierarchy: each role includes the rights of the one before it.
GRANT ostrich_viewer        TO ostrich_analyst;
GRANT ostrich_analyst       TO ostrich_rollup_editor;
GRANT ostrich_analyst       TO ostrich_engineer;
GRANT ostrich_engineer      TO ostrich_admin;
GRANT ostrich_rollup_editor TO ostrich_admin;
