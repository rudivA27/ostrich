-- 0002: instance settings, sources, collectors, signal types and tags.

-- Site-specific settings (site name, time zone, production-day start, ...).
CREATE TABLE ostrich.instance_setting (
  key         text PRIMARY KEY,
  value       jsonb NOT NULL,
  description text,
  updated_at  timestamptz NOT NULL DEFAULT now()
);

INSERT INTO ostrich.instance_setting (key, value, description) VALUES
  ('site.name',              '"Unnamed site"',  'Display name of this site'),
  ('site.time_zone',         '"UTC"',           'IANA time zone used for reports'),
  ('site.production_day_start', '"06:00"',      'Local time when the production day starts'),
  ('storage.compress_after', '"1 day"',         'Age after which raw chunks are compressed (lossless)'),
  ('storage.raw_retention',  '"forever"',       'Raw values are never deleted');

-- Collector instances (one Windows service each, usually on a SCADA or OPC UA server).
CREATE TABLE ostrich.collector (
  collector_id integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  name         text NOT NULL UNIQUE,
  host         text,
  version      text,
  enabled      boolean NOT NULL DEFAULT true,
  created_at   timestamptz NOT NULL DEFAULT now()
);

-- Latest health report per collector (one row each, upserted).
CREATE TABLE ostrich.collector_status (
  collector_id     integer PRIMARY KEY REFERENCES ostrich.collector,
  reported_at      timestamptz NOT NULL,
  state            text NOT NULL,           -- 'running' | 'degraded' | 'stopped'
  values_per_sec   double precision,
  buffer_rows      bigint,
  buffer_bytes     bigint,
  buffer_capacity_bytes bigint,
  last_error       text,
  details          jsonb
);

-- Data sources (an OPC UA server, an MQTT broker, a CSV folder, ...).
CREATE TABLE ostrich.source (
  source_id    integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  name         text NOT NULL UNIQUE,
  kind         text NOT NULL CHECK (kind IN ('opcua','mqtt','csv','sql','plc','calc','loadgen')),
  collector_id integer REFERENCES ostrich.collector,
  endpoint     text,                          -- e.g. opc.tcp://wincc01:4862
  settings     jsonb NOT NULL DEFAULT '{}',   -- security policy, credentials ref, limits
  enabled      boolean NOT NULL DEFAULT true,
  created_at   timestamptz NOT NULL DEFAULT now(),
  updated_at   timestamptz NOT NULL DEFAULT now()
);

-- Default logging-filter settings per signal type (industry rule of thumb:
-- compression deviation <= instrument accuracy, exception deviation = half of it).
CREATE TABLE ostrich.signal_type (
  name          text PRIMARY KEY,
  description   text,
  log_mode      text NOT NULL CHECK (log_mode IN ('filtered','on_change','all')),
  exc_dev       double precision,   -- engineering units; NULL = use exc_dev_pct
  exc_dev_pct   double precision,   -- % of span
  exc_max       interval,
  comp_dev      double precision,
  comp_dev_pct  double precision,
  comp_min      interval NOT NULL DEFAULT '0',
  comp_max      interval,           -- heartbeat: max time between stored values
  step          boolean NOT NULL DEFAULT false
);

INSERT INTO ostrich.signal_type
  (name, description, log_mode, exc_dev, exc_dev_pct, exc_max, comp_dev, comp_dev_pct, comp_max, step) VALUES
  ('analog',      'Generic analogue (fallback)',            'filtered',  NULL, 0.1,  '10 min', NULL, 0.2,  '1 hour',   false),
  ('temperature', 'Temperature in degC',                    'filtered',  0.5,  NULL, '10 min', 1.0,  NULL, '1 hour',   false),
  ('process',     'Pressure, flow, level',                  'filtered',  NULL, 0.1,  '10 min', NULL, 0.2,  '1 hour',   false),
  ('position',    'Valve position, motor speed (%)',        'filtered',  NULL, 0.1,  '10 min', 0,    NULL, '1 hour',   false),
  ('analyser',    'Analysers and quality (pH, density)',    'filtered',  NULL, 0.05, '10 min', NULL, 0.1,  '1 hour',   false),
  ('counter',     'Totalisers and counters',                'filtered',  0,    NULL, '10 min', 0,    NULL, '1 hour',   false),
  ('digital',     'Booleans, states, modes',                'on_change', NULL, NULL, NULL,     NULL, NULL, '24 hours', true),
  ('setpoint',    'Setpoints and integers',                 'on_change', NULL, NULL, NULL,     NULL, NULL, '8 hours',  true),
  ('critical',    'Critical or compliance tags',            'all',       NULL, NULL, NULL,     NULL, NULL, NULL,       false);

-- Tags. Filter columns left NULL inherit from the tag's signal type.
CREATE TABLE ostrich.tag (
  tag_id        integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  name          text NOT NULL UNIQUE,
  description   text,
  data_type     text NOT NULL CHECK (data_type IN ('double','long','bool','string')),
  signal_type   text NOT NULL REFERENCES ostrich.signal_type,
  unit          text,
  span_lo       double precision,
  span_hi       double precision,
  source_id     integer NOT NULL REFERENCES ostrich.source,
  source_addr   text NOT NULL,                -- OPC UA NodeId, MQTT topic, PLC address
  sample_ms     integer NOT NULL DEFAULT 1000 CHECK (sample_ms > 0),
  log_mode      text CHECK (log_mode IN ('filtered','on_change','all')),
  exc_dev       double precision,
  exc_dev_pct   double precision,
  exc_max       interval,
  comp_dev      double precision,
  comp_dev_pct  double precision,
  comp_min      interval,
  comp_max      interval,
  step          boolean,
  is_counter    boolean NOT NULL DEFAULT false,
  area          text,                          -- asset hierarchy, e.g. 'Plant1/Line2'
  enabled       boolean NOT NULL DEFAULT true,
  created_at    timestamptz NOT NULL DEFAULT now(),
  updated_at    timestamptz NOT NULL DEFAULT now(),
  CHECK (span_hi IS NULL OR span_lo IS NULL OR span_hi > span_lo)
);
CREATE INDEX tag_source_idx ON ostrich.tag (source_id);
CREATE INDEX tag_area_idx   ON ostrich.tag (area);

-- Old names keep pointing at the same history after a rename.
CREATE TABLE ostrich.tag_alias (
  alias      text PRIMARY KEY,
  tag_id     integer NOT NULL REFERENCES ostrich.tag,
  created_at timestamptz NOT NULL DEFAULT now()
);

-- Effective filter settings: tag overrides, else signal-type defaults,
-- with percentage deviations converted to engineering units using the span.
CREATE VIEW ostrich.tag_effective AS
SELECT t.tag_id, t.name, t.data_type, t.signal_type, t.source_id, t.source_addr, t.sample_ms,
       COALESCE(t.log_mode, s.log_mode) AS log_mode,
       COALESCE(t.exc_dev, s.exc_dev,
                COALESCE(t.exc_dev_pct, s.exc_dev_pct) / 100.0 * (t.span_hi - t.span_lo)) AS exc_dev,
       COALESCE(t.exc_max, s.exc_max) AS exc_max,
       COALESCE(t.comp_dev, s.comp_dev,
                COALESCE(t.comp_dev_pct, s.comp_dev_pct) / 100.0 * (t.span_hi - t.span_lo)) AS comp_dev,
       COALESCE(t.comp_min, s.comp_min) AS comp_min,
       COALESCE(t.comp_max, s.comp_max) AS comp_max,
       COALESCE(t.step, s.step) AS step,
       t.is_counter, t.enabled
FROM ostrich.tag t
JOIN ostrich.signal_type s ON s.name = t.signal_type;

-- Audit trail for configuration changes. The acting user is taken from the
-- session setting ostrich.actor (set by the Ostrich server), else the DB user.
CREATE TABLE ostrich.audit_log (
  audit_id   bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  at         timestamptz NOT NULL DEFAULT now(),
  actor      text NOT NULL,
  action     text NOT NULL,            -- INSERT | UPDATE | DELETE
  entity     text NOT NULL,            -- table name
  entity_key text,
  old_value  jsonb,
  new_value  jsonb
);
CREATE INDEX audit_log_entity_idx ON ostrich.audit_log (entity, entity_key, at);

CREATE FUNCTION ostrich.audit_trigger() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, ostrich AS $$
DECLARE
  k text;
BEGIN
  k := CASE TG_OP WHEN 'DELETE' THEN to_jsonb(OLD) ->> TG_ARGV[0] ELSE to_jsonb(NEW) ->> TG_ARGV[0] END;
  INSERT INTO ostrich.audit_log (actor, action, entity, entity_key, old_value, new_value)
  VALUES (COALESCE(NULLIF(current_setting('ostrich.actor', true), ''), session_user),
          TG_OP, TG_TABLE_NAME, k,
          CASE WHEN TG_OP <> 'INSERT' THEN to_jsonb(OLD) END,
          CASE WHEN TG_OP <> 'DELETE' THEN to_jsonb(NEW) END);
  RETURN NULL;
END $$;

CREATE TRIGGER tag_audit              AFTER INSERT OR UPDATE OR DELETE ON ostrich.tag
  FOR EACH ROW EXECUTE FUNCTION ostrich.audit_trigger('tag_id');
CREATE TRIGGER signal_type_audit      AFTER INSERT OR UPDATE OR DELETE ON ostrich.signal_type
  FOR EACH ROW EXECUTE FUNCTION ostrich.audit_trigger('name');
CREATE TRIGGER source_audit           AFTER INSERT OR UPDATE OR DELETE ON ostrich.source
  FOR EACH ROW EXECUTE FUNCTION ostrich.audit_trigger('source_id');
CREATE TRIGGER instance_setting_audit AFTER INSERT OR UPDATE OR DELETE ON ostrich.instance_setting
  FOR EACH ROW EXECUTE FUNCTION ostrich.audit_trigger('key');

-- Keep updated_at current.
CREATE FUNCTION ostrich.touch_updated_at() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN NEW.updated_at := now(); RETURN NEW; END $$;
CREATE TRIGGER tag_touch    BEFORE UPDATE ON ostrich.tag    FOR EACH ROW EXECUTE FUNCTION ostrich.touch_updated_at();
CREATE TRIGGER source_touch BEFORE UPDATE ON ostrich.source FOR EACH ROW EXECUTE FUNCTION ostrich.touch_updated_at();
CREATE TRIGGER setting_touch BEFORE UPDATE ON ostrich.instance_setting FOR EACH ROW EXECUTE FUNCTION ostrich.touch_updated_at();
