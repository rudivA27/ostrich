-- 0006: collectors enrol with the server and pull their configuration over HTTP.

-- Collector identity: a secret key (only its SHA-256 hash is stored) and an approval state.
--   waiting  = created in the web interface, no collector has enrolled under this name yet
--   pending  = a collector enrolled and waits for an engineer to approve it
--   approved = may collect and upload values
--   rejected = refused by an engineer
ALTER TABLE ostrich.collector
  ADD COLUMN state         text NOT NULL DEFAULT 'waiting' CHECK (state IN ('waiting','pending','approved','rejected')),
  ADD COLUMN key_hash      bytea,
  ADD COLUMN enrolled_at   timestamptz,
  ADD COLUMN enrolled_from text;

-- Configuration revision: bumped by any change a collector cares about, so collectors can
-- ask "anything new since revision N?" cheaply.
CREATE TABLE ostrich.config_state (
  id         boolean PRIMARY KEY DEFAULT true CHECK (id),
  revision   bigint NOT NULL DEFAULT 1,
  changed_at timestamptz NOT NULL DEFAULT now()
);
INSERT INTO ostrich.config_state DEFAULT VALUES;

-- Statement triggers with transition tables: one bump per statement, and only when rows changed.
CREATE FUNCTION ostrich.bump_config_revision() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, ostrich AS $$
BEGIN
  IF EXISTS (SELECT 1 FROM changed) THEN
    UPDATE ostrich.config_state SET revision = revision + 1, changed_at = now();
  END IF;
  RETURN NULL;
END $$;

DO $$
DECLARE t text;
BEGIN
  FOREACH t IN ARRAY ARRAY['tag', 'source', 'signal_type', 'collector'] LOOP
    EXECUTE format('CREATE TRIGGER %I AFTER INSERT ON ostrich.%I REFERENCING NEW TABLE AS changed
                    FOR EACH STATEMENT EXECUTE FUNCTION ostrich.bump_config_revision()', t || '_rev_ins', t);
    EXECUTE format('CREATE TRIGGER %I AFTER UPDATE ON ostrich.%I REFERENCING NEW TABLE AS changed
                    FOR EACH STATEMENT EXECUTE FUNCTION ostrich.bump_config_revision()', t || '_rev_upd', t);
    EXECUTE format('CREATE TRIGGER %I AFTER DELETE ON ostrich.%I REFERENCING OLD TABLE AS changed
                    FOR EACH STATEMENT EXECUTE FUNCTION ostrich.bump_config_revision()', t || '_rev_del', t);
  END LOOP;
END $$;

-- Never copy key hashes into the audit log.
CREATE OR REPLACE FUNCTION ostrich.audit_trigger() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, ostrich AS $$
DECLARE
  k text;
  o jsonb := CASE WHEN TG_OP <> 'INSERT' THEN to_jsonb(OLD) - 'key_hash' END;
  n jsonb := CASE WHEN TG_OP <> 'DELETE' THEN to_jsonb(NEW) - 'key_hash' END;
BEGIN
  k := COALESCE(n, o) ->> TG_ARGV[0];
  INSERT INTO ostrich.audit_log (actor, action, entity, entity_key, old_value, new_value)
  VALUES (COALESCE(NULLIF(current_setting('ostrich.actor', true), ''), session_user),
          TG_OP, TG_TABLE_NAME, k, o, n);
  RETURN NULL;
END $$;

-- Latest value per tag for the web interface (uses the (tag_id, ts) primary key index).
CREATE FUNCTION ostrich.last_values(tag_ids integer[])
RETURNS TABLE (tag_id integer, ts timestamptz, value_double double precision, value_long bigint,
               value_bool boolean, value_text text, quality integer)
LANGUAGE sql STABLE PARALLEL SAFE AS $$
  SELECT t.id, v.ts, v.value_double, v.value_long, v.value_bool, v.value_text, v.quality
  FROM unnest(tag_ids) AS t(id)
  CROSS JOIN LATERAL (
    SELECT x.ts, x.value_double, x.value_long, x.value_bool, NULL::text AS value_text, x.quality
    FROM ostrich.tag_value x WHERE x.tag_id = t.id ORDER BY x.ts DESC LIMIT 1
  ) v
  UNION ALL
  SELECT t.id, v.ts, NULL, NULL, NULL, v.value_text, v.quality
  FROM unnest(tag_ids) AS t(id)
  CROSS JOIN LATERAL (
    SELECT x.ts, x.value_text, x.quality FROM ostrich.tag_value_text x WHERE x.tag_id = t.id ORDER BY x.ts DESC LIMIT 1
  ) v
$$;

GRANT SELECT ON ostrich.config_state TO ostrich_viewer, ostrich_collector;
GRANT EXECUTE ON FUNCTION ostrich.last_values(integer[]) TO ostrich_viewer, ostrich_service;
-- The server receives collector uploads and status reports on the collectors' behalf.
GRANT ostrich_collector TO ostrich_service;
GRANT DELETE ON ostrich.collector_status TO ostrich_service;
