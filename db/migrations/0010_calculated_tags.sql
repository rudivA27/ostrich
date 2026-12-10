-- 0010: calculated tags. A calculated tag has no raw values: its hourly and daily rollups are
-- worked out by a formula over the reported (corrected) rollups of other tags, for example
-- [Line1.Tonnes] + [Line2.Tonnes] or [Mill.kWh] / [Mill.Tonnes]. The formula is versioned: every
-- change adds a version (who, when, why, and from when it applies); versions are never changed.
-- The Ostrich server parses and evaluates formulas; the database never runs formula text.

INSERT INTO ostrich.source (name, kind, settings)
SELECT 'Calculated tags', 'calc', '{"builtin":true}'
WHERE NOT EXISTS (SELECT 1 FROM ostrich.source WHERE kind = 'calc');

CREATE FUNCTION ostrich.is_calc_tag(p_tag integer) RETURNS boolean
LANGUAGE sql STABLE PARALLEL SAFE AS $$
  SELECT EXISTS (SELECT 1 FROM ostrich.tag t JOIN ostrich.source s USING (source_id) WHERE t.tag_id = p_tag AND s.kind = 'calc')
$$;

CREATE TABLE ostrich.tag_formula (
  formula_id  bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  tag_id      integer     NOT NULL REFERENCES ostrich.tag,
  version     integer     NOT NULL,
  formula     text        NOT NULL CHECK (length(btrim(formula)) > 0),
  result      text        NOT NULL CHECK (result IN ('total', 'value')),  -- total: adds up over time (t, kWh); value: an average or ratio
  inputs      integer[]   NOT NULL,           -- tags the formula reads (checked by the server)
  valid_from  timestamptz,                    -- NULL: applies to all history
  reason      text        NOT NULL CHECK (length(btrim(reason)) >= 3),
  created_by  text        NOT NULL,
  created_at  timestamptz NOT NULL DEFAULT now(),
  UNIQUE (tag_id, version)
);
CREATE INDEX tag_formula_inputs_idx ON ostrich.tag_formula USING gin (inputs);

CREATE FUNCTION ostrich.tag_formula_is_append_only() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
  RAISE EXCEPTION 'Formula history is append-only: % is not allowed. Add a new version instead.', TG_OP
    USING ERRCODE = 'insufficient_privilege';
END $$;
CREATE TRIGGER tag_formula_no_update BEFORE UPDATE OR DELETE ON ostrich.tag_formula
  FOR EACH ROW EXECUTE FUNCTION ostrich.tag_formula_is_append_only();
CREATE TRIGGER tag_formula_no_truncate BEFORE TRUNCATE ON ostrich.tag_formula
  FOR EACH STATEMENT EXECUTE FUNCTION ostrich.tag_formula_is_append_only();

-- Ranges of calculated-tag rollups to work out again (inputs recalculated or corrected, new formula).
CREATE TABLE ostrich.calc_dirty (
  id        bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  tag_id    integer     NOT NULL,
  level     text        NOT NULL CHECK (level IN ('1h', '1d')),
  from_ts   timestamptz NOT NULL,
  to_ts     timestamptz NOT NULL,
  marked_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX calc_dirty_tag_idx ON ostrich.calc_dirty (tag_id, level);

-- Progress of calculated tags per level (never ahead of the level itself).
ALTER TABLE ostrich.rollup_state DROP CONSTRAINT rollup_state_level_check;
ALTER TABLE ostrich.rollup_state ADD CONSTRAINT rollup_state_level_check CHECK (level IN ('1m', '1h', '1d', 'calc_1h', 'calc_1d'));
INSERT INTO ostrich.rollup_state (level) VALUES ('calc_1h'), ('calc_1d');

-- Calculated tags that read any of p_tags, directly or through other calculated tags.
CREATE FUNCTION ostrich.calc_dependents(p_tags integer[]) RETURNS TABLE (tag_id integer)
LANGUAGE sql STABLE AS $$
  WITH RECURSIVE d(tag_id) AS (
    SELECT DISTINCT f.tag_id FROM ostrich.tag_formula f WHERE f.inputs && p_tags
    UNION
    SELECT f.tag_id FROM ostrich.tag_formula f JOIN d ON d.tag_id = ANY (f.inputs)
  )
  SELECT tag_id FROM d
$$;

-- Marks the dependents of p_tags for recalculation over [p_from, p_to) at one level.
CREATE FUNCTION ostrich.mark_calc_dirty(p_tags integer[], p_level text, p_from timestamptz, p_to timestamptz) RETURNS integer
LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, public, ostrich AS $$
  WITH ins AS (
    INSERT INTO ostrich.calc_dirty (tag_id, level, from_ts, to_ts)
    SELECT d.tag_id, p_level, p_from, p_to FROM ostrich.calc_dependents(p_tags) d
    WHERE p_to > p_from
    RETURNING 1)
  SELECT count(*)::integer FROM ins
$$;

-- A correction of an input changes the calculated tags that read it (the day too, for an hour).
CREATE FUNCTION ostrich.rollup_edit_marks_calc() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, public, ostrich AS $$
DECLARE
  tz text := ostrich.site_tz();
  b_end timestamptz;
  day timestamptz;
BEGIN
  IF NEW.level = '1h' THEN
    SELECT bucket_end INTO b_end FROM ostrich.calc_1h WHERE tag_id = NEW.tag_id AND bucket = NEW.bucket;
    PERFORM ostrich.mark_calc_dirty(ARRAY[NEW.tag_id], '1h', NEW.bucket, COALESCE(b_end, NEW.bucket + interval '1 hour'));
    day := ostrich.bucket_of(NEW.bucket, interval '1 day', tz, ostrich.day_offset());
    PERFORM ostrich.mark_calc_dirty(ARRAY[NEW.tag_id], '1d', day, ((day AT TIME ZONE tz) + interval '1 day') AT TIME ZONE tz);
  ELSE
    SELECT bucket_end INTO b_end FROM ostrich.calc_1d WHERE tag_id = NEW.tag_id AND bucket = NEW.bucket;
    PERFORM ostrich.mark_calc_dirty(ARRAY[NEW.tag_id], '1d', NEW.bucket, COALESCE(b_end, NEW.bucket + interval '1 day'));
  END IF;
  RETURN NULL;
END $$;
CREATE TRIGGER rollup_edit_marks_calc AFTER INSERT ON ostrich.rollup_edit
  FOR EACH ROW EXECUTE FUNCTION ostrich.rollup_edit_marks_calc();

-- A new formula version recalculates the tag from when it applies.
CREATE FUNCTION ostrich.tag_formula_marks_calc() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, public, ostrich AS $$
DECLARE
  first_ts timestamptz;
BEGIN
  -- From the first day any input (or an input of an input) has data.
  WITH RECURSIVE ins(t) AS (
    SELECT unnest(NEW.inputs)
    UNION
    SELECT unnest(f.inputs) FROM ostrich.tag_formula f JOIN ins ON f.tag_id = ins.t
  )
  SELECT min(c.bucket) INTO first_ts FROM ostrich.calc_1d c WHERE c.tag_id IN (SELECT t FROM ins);
  first_ts := GREATEST(COALESCE(NEW.valid_from, first_ts), first_ts);
  IF first_ts IS NOT NULL THEN
    INSERT INTO ostrich.calc_dirty (tag_id, level, from_ts, to_ts)
    VALUES (NEW.tag_id, '1h', first_ts, now() + interval '1 day'), (NEW.tag_id, '1d', first_ts, now() + interval '1 day');
    -- and everything that reads this tag
    INSERT INTO ostrich.calc_dirty (tag_id, level, from_ts, to_ts)
    SELECT d.tag_id, l, first_ts, now() + interval '1 day'
    FROM ostrich.calc_dependents(ARRAY[NEW.tag_id]) d, unnest(ARRAY['1h', '1d']) l
    WHERE d.tag_id <> NEW.tag_id;
  END IF;
  RETURN NULL;
END $$;
CREATE TRIGGER tag_formula_marks_calc AFTER INSERT ON ostrich.tag_formula
  FOR EACH ROW EXECUTE FUNCTION ostrich.tag_formula_marks_calc();

-- Rollups from raw data never touch calculated tags (they have no raw values).
CREATE OR REPLACE FUNCTION ostrich.rollup_refresh(p_level text, p_from timestamptz, p_to timestamptz, p_tags integer[] DEFAULT NULL)
RETURNS bigint LANGUAGE plpgsql AS $$
#variable_conflict use_column
DECLARE
  ids integer[] := ARRAY(
    SELECT t.tag_id FROM ostrich.tag t JOIN ostrich.source s USING (source_id)
    WHERE t.data_type <> 'string' AND s.kind <> 'calc' AND (p_tags IS NULL OR t.tag_id = ANY (p_tags))
    ORDER BY t.tag_id);
  tz text := ostrich.site_tz();
  off interval := ostrich.day_offset();
  n bigint;
BEGIN
  IF p_to <= p_from OR cardinality(ids) = 0 THEN RETURN 0; END IF;
  IF p_level = '1m' THEN
    DELETE FROM ostrich.calc_1m WHERE tag_id = ANY (ids) AND bucket >= p_from AND bucket < p_to;
    INSERT INTO ostrich.calc_1m (tag_id, bucket, bucket_end, avg, min, max, first, last, count, good_count, good_seconds, integral, delta, total)
    SELECT * FROM ostrich.calc_rollup(ids, p_from, p_to, interval '1 minute', 'UTC') r WHERE r.count > 0;
  ELSIF p_level = '1h' THEN
    DELETE FROM ostrich.calc_1h WHERE tag_id = ANY (ids) AND bucket >= p_from AND bucket < p_to;
    INSERT INTO ostrich.calc_1h (tag_id, bucket, bucket_end, avg, min, max, first, last, count, good_count, good_seconds, integral, delta, total)
    SELECT * FROM ostrich.calc_rollup(ids, p_from, p_to, interval '1 hour', tz);
  ELSIF p_level = '1d' THEN
    DELETE FROM ostrich.calc_1d WHERE tag_id = ANY (ids) AND bucket >= p_from AND bucket < p_to;
    IF ostrich.days_from_hours() THEN
      INSERT INTO ostrich.calc_1d (tag_id, bucket, bucket_end, avg, min, max, first, last, count, good_count, good_seconds, integral, delta, total)
      SELECT r.tag_id, b, ((b AT TIME ZONE tz) + interval '1 day') AT TIME ZONE tz,
             sum(r.integral) / NULLIF(sum(r.good_seconds), 0), min(r.min), max(r.max),
             first(r.first, r.bucket) FILTER (WHERE r.first IS NOT NULL),
             last(r.last, r.bucket) FILTER (WHERE r.last IS NOT NULL),
             sum(r.count), sum(r.good_count), sum(r.good_seconds), sum(r.integral), sum(r.delta), sum(r.total)
      FROM ostrich.calc_1h r, LATERAL ostrich.bucket_of(r.bucket, interval '1 day', tz, off) b
      WHERE r.tag_id = ANY (ids) AND r.bucket >= p_from AND r.bucket < p_to
      GROUP BY r.tag_id, b
      HAVING b >= p_from;
    ELSE
      INSERT INTO ostrich.calc_1d (tag_id, bucket, bucket_end, avg, min, max, first, last, count, good_count, good_seconds, integral, delta, total)
      SELECT * FROM ostrich.calc_rollup(ids, p_from, p_to, interval '1 day', tz, off);
    END IF;
  ELSE
    RAISE EXCEPTION 'Unknown rollup level %', p_level;
  END IF;
  GET DIAGNOSTICS n = ROW_COUNT;
  RETURN n;
END $$;

-- A full recalculation from a date also rewinds the calculated tags.
CREATE OR REPLACE FUNCTION ostrich.request_recalc(p_tags integer[], p_from timestamptz, p_levels text[] DEFAULT ARRAY['1m', '1h', '1d'])
RETURNS void LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, public, ostrich AS $$
DECLARE
  tz text := ostrich.site_tz();
  calc integer[];
BEGIN
  p_from := GREATEST(p_from, (SELECT ts FROM ostrich.tag_value ORDER BY ts LIMIT 1));
  IF p_from IS NULL THEN RETURN; END IF;
  IF p_tags IS NULL THEN
    UPDATE ostrich.rollup_state
    SET done_until = LEAST(done_until, CASE level
                         WHEN '1m' THEN date_trunc('minute', p_from)
                         WHEN '1h' THEN ostrich.bucket_of(p_from, interval '1 hour', tz)
                         WHEN 'calc_1h' THEN ostrich.bucket_of(p_from, interval '1 hour', tz)
                         ELSE ostrich.bucket_of(p_from, interval '1 day', tz, ostrich.day_offset()) END),
        updated_at = now()
    WHERE (level = ANY (p_levels) OR level = ANY (ARRAY(SELECT 'calc_' || l FROM unnest(p_levels) l)))
      AND done_until IS NOT NULL;
  ELSE
    PERFORM ostrich.mark_dirty(p_tags, p_from, now());
    -- Calculated tags named directly are worked out again from their inputs.
    calc := ARRAY(SELECT t FROM unnest(p_tags) t WHERE ostrich.is_calc_tag(t));
    IF cardinality(calc) > 0 THEN
      INSERT INTO ostrich.calc_dirty (tag_id, level, from_ts, to_ts)
      SELECT t, l, p_from, now() + interval '1 day' FROM unnest(calc) t, unnest(ARRAY['1h', '1d']) l
      WHERE l = ANY (p_levels);
    END IF;
  END IF;
  INSERT INTO ostrich.audit_log (actor, action, entity, entity_key, new_value)
  VALUES (COALESCE(NULLIF(current_setting('ostrich.actor', true), ''), session_user), 'RECALCULATE', 'rollups',
          CASE WHEN p_tags IS NULL THEN 'all tags' ELSE cardinality(p_tags) || ' tag(s)' END,
          jsonb_build_object('tags', p_tags, 'from', p_from, 'levels', p_levels));
END $$;

CREATE TRIGGER tag_formula_audit AFTER INSERT ON ostrich.tag_formula
  FOR EACH ROW EXECUTE FUNCTION ostrich.audit_trigger('formula_id');

CREATE VIEW ostrich.v_tag_formula AS
SELECT t.name AS tag, t.unit, f.version, f.formula, f.result, f.valid_from, f.reason, f.created_by, f.created_at,
       (f.version = max(f.version) OVER (PARTITION BY f.tag_id)) AS is_current
FROM ostrich.tag_formula f JOIN ostrich.tag t USING (tag_id);

GRANT SELECT ON ostrich.tag_formula, ostrich.calc_dirty, ostrich.v_tag_formula TO ostrich_viewer;
GRANT INSERT ON ostrich.tag_formula TO ostrich_engineer;
GRANT INSERT, UPDATE, DELETE ON ostrich.calc_dirty TO ostrich_service;
REVOKE EXECUTE ON FUNCTION ostrich.mark_calc_dirty(integer[], text, timestamptz, timestamptz) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION ostrich.mark_calc_dirty(integer[], text, timestamptz, timestamptz) TO ostrich_service, ostrich_engineer;
