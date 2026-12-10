-- 0007: rollups (1 minute, 1 hour, 1 day) in their own tables, manual corrections with a full
-- version history, the reported layer, and the historian SQL functions.
--
-- Three layers:
--   calculated  calc_1m, calc_1h, calc_1d   written by the Ostrich server's rollup job from raw data
--   edits       rollup_edit                  append-only corrections by Rollup editors
--   reported    report_1h, report_1d         calculated values overridden by the latest edit
--
-- Raw data is never changed or deleted by any of this.

-- Settings -------------------------------------------------------------------------------------

-- Per-tag override of the time unit of a rate, for totals (e.g. '1 hour' for m3/h). When NULL
-- the unit text is used: ".../h", ".../min", ".../s", ".../d".
ALTER TABLE ostrich.tag ADD COLUMN rate_period interval CHECK (rate_period IS NULL OR rate_period > '0');

COMMENT ON COLUMN ostrich.tag.rate_period IS
  'Time unit of a rate for totals (1 hour for m3/h). NULL = taken from the unit text; no total when it has none.';

-- Seconds per rate unit: the total of a rate over a period is its integral divided by this.
CREATE FUNCTION ostrich.rate_seconds(unit text, rate_period interval) RETURNS double precision
LANGUAGE sql IMMUTABLE PARALLEL SAFE AS $$
  SELECT CASE
    WHEN rate_period IS NOT NULL THEN extract(epoch FROM rate_period)::double precision
    WHEN unit ~* '/\s*(h|hr|hrs|hour|hours|uur)\s*$' THEN 3600
    WHEN unit ~* '/\s*(min|mins|minute|minutes)\s*$' THEN 60
    WHEN unit ~* '/\s*(s|sec|secs|second|seconds)\s*$' THEN 1
    WHEN unit ~* '/\s*(d|day|days|dag)\s*$' THEN 86400
  END
$$;

CREATE FUNCTION ostrich.setting_text(p_key text, p_default text) RETURNS text
LANGUAGE sql STABLE PARALLEL SAFE AS $$
  SELECT COALESCE((SELECT value #>> '{}' FROM ostrich.instance_setting WHERE key = p_key), p_default)
$$;

-- The site's time zone (reports and daily buckets) and the start of the production day.
CREATE FUNCTION ostrich.site_tz() RETURNS text
LANGUAGE sql STABLE PARALLEL SAFE AS $$ SELECT ostrich.setting_text('site.time_zone', 'UTC') $$;

CREATE FUNCTION ostrich.day_offset() RETURNS interval
LANGUAGE sql STABLE PARALLEL SAFE AS $$ SELECT ostrich.setting_text('site.production_day_start', '00:00')::interval $$;

-- Numeric value of a raw row (booleans as 1/0).
CREATE FUNCTION ostrich.num(d double precision, l bigint, b boolean) RETURNS double precision
LANGUAGE sql IMMUTABLE PARALLEL SAFE AS $$
  SELECT COALESCE(d, l::double precision, CASE WHEN b THEN 1.0 WHEN NOT b THEN 0.0 END)
$$;

CREATE FUNCTION ostrich.is_good(quality integer) RETURNS boolean
LANGUAGE sql IMMUTABLE PARALLEL SAFE AS $$ SELECT ((quality >> 30) & 3) = 0 $$;

-- Start of the bucket that holds ts, for buckets of p_width in time zone p_tz shifted by p_offset
-- (a 1 day bucket with offset 06:00 is the production day 06:00 to 06:00 local time).
CREATE FUNCTION ostrich.bucket_of(ts timestamptz, p_width interval, p_tz text DEFAULT 'UTC', p_offset interval DEFAULT '0')
RETURNS timestamptz LANGUAGE sql STABLE PARALLEL SAFE AS $$
  SELECT time_bucket(p_width, ts AT TIME ZONE p_tz, p_offset) AT TIME ZONE p_tz
$$;

-- Hourly buckets are local hours; they line up with the daily buckets as long as the time zone
-- is a whole number of hours from UTC (true for almost every site). Otherwise days are
-- calculated from raw data instead of from hours.
CREATE FUNCTION ostrich.days_from_hours() RETURNS boolean
LANGUAGE sql STABLE PARALLEL SAFE AS $$
  SELECT extract(minute FROM ostrich.day_offset()) = 0
     AND NOT EXISTS (SELECT 1 FROM pg_timezone_names
                     WHERE name = ostrich.site_tz() AND extract(minute FROM utc_offset) <> 0)
$$;

-- Calculated layer --------------------------------------------------------------------------------
--   avg          time-weighted average of Good values (interpolated between stored values for
--                analogue tags, held for step tags)
--   min, max     over Good values, including the interpolated values at the bucket edges
--   first, last  first and last Good stored value in the bucket
--   count        stored values in the bucket, good_count of them Good
--   good_seconds time covered by Good values
--   integral     area under the curve (value x seconds)
--   delta        counter tags: increase in the bucket, a decrease counts as a reset to zero
--   total        counter tags: delta; rate tags: integral / rate unit; otherwise NULL

CREATE TABLE ostrich.calc_1m (
  tag_id       integer          NOT NULL,
  bucket       timestamptz      NOT NULL,
  bucket_end   timestamptz      NOT NULL,
  avg          double precision,
  min          double precision,
  max          double precision,
  first        double precision,
  last         double precision,
  count        integer          NOT NULL DEFAULT 0,
  good_count   integer          NOT NULL DEFAULT 0,
  good_seconds double precision NOT NULL DEFAULT 0,
  integral     double precision,
  delta        double precision,
  total        double precision,
  computed_at  timestamptz      NOT NULL DEFAULT now(),
  PRIMARY KEY (tag_id, bucket)
);
CREATE TABLE ostrich.calc_1h (LIKE ostrich.calc_1m INCLUDING ALL);
CREATE TABLE ostrich.calc_1d (LIKE ostrich.calc_1m INCLUDING ALL);

SELECT create_hypertable('ostrich.calc_1m', by_range('bucket', INTERVAL '7 days'));
SELECT create_hypertable('ostrich.calc_1h', by_range('bucket', INTERVAL '90 days'));
SELECT create_hypertable('ostrich.calc_1d', by_range('bucket', INTERVAL '3 years'));

ALTER TABLE ostrich.calc_1m SET (timescaledb.compress, timescaledb.compress_segmentby = 'tag_id', timescaledb.compress_orderby = 'bucket');
SELECT add_compression_policy('ostrich.calc_1m', INTERVAL '14 days', if_not_exists => true);
ALTER TABLE ostrich.calc_1h SET (timescaledb.compress, timescaledb.compress_segmentby = 'tag_id', timescaledb.compress_orderby = 'bucket');
SELECT add_compression_policy('ostrich.calc_1h', INTERVAL '180 days', if_not_exists => true);

-- Rollup job progress: every bucket before done_until is calculated.
CREATE TABLE ostrich.rollup_state (
  level      text PRIMARY KEY CHECK (level IN ('1m', '1h', '1d')),
  done_until timestamptz,
  updated_at timestamptz NOT NULL DEFAULT now(),
  last_error text
);
INSERT INTO ostrich.rollup_state (level) VALUES ('1m'), ('1h'), ('1d');

-- Hours whose rollups must be recalculated (late data, or a request from an engineer).
CREATE TABLE ostrich.rollup_dirty (
  tag_id    integer     NOT NULL,
  hour      timestamptz NOT NULL,
  marked_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (tag_id, hour)
);
CREATE INDEX rollup_dirty_hour_idx ON ostrich.rollup_dirty (hour);

-- Marks the hours from p_from to p_to (plus one hour either side, because interpolation
-- reaches into the neighbouring hours) for recalculation, where they were already calculated.
CREATE FUNCTION ostrich.mark_dirty(p_tags integer[], p_from timestamptz, p_to timestamptz) RETURNS integer
LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, public, ostrich AS $$
  WITH ins AS (
    INSERT INTO ostrich.rollup_dirty (tag_id, hour)
    SELECT t, h
    FROM unnest(p_tags) t,
         generate_series(ostrich.bucket_of(p_from, interval '1 hour', ostrich.site_tz()) - interval '1 hour',
                         ostrich.bucket_of(p_to, interval '1 hour', ostrich.site_tz()) + interval '1 hour', interval '1 hour') h
    WHERE h < (SELECT COALESCE(done_until, '-infinity') FROM ostrich.rollup_state WHERE level = '1m')
    ON CONFLICT DO NOTHING RETURNING 1)
  SELECT count(*)::integer FROM ins
$$;

-- The calculation itself: rollups of p_tags for buckets of p_width between p_from and p_to,
-- straight from raw data. Values outside the range are only used to interpolate or hold into
-- it, so the result for a range never depends on how the work was split up. The newest value
-- of a tag holds until p_now.
CREATE FUNCTION ostrich.calc_rollup(
  p_tags integer[], p_from timestamptz, p_to timestamptz, p_width interval,
  p_tz text DEFAULT 'UTC', p_offset interval DEFAULT '0', p_now timestamptz DEFAULT now())
RETURNS TABLE (tag_id integer, bucket timestamptz, bucket_end timestamptz,
               avg double precision, min double precision, max double precision,
               first double precision, last double precision,
               count integer, good_count integer, good_seconds double precision,
               integral double precision, delta double precision, total double precision)
LANGUAGE sql STABLE PARALLEL SAFE AS $$
WITH tags AS (
  SELECT e.tag_id,
         COALESCE(e.step, false) OR e.data_type = 'bool' OR (e.data_type = 'long' AND e.log_mode = 'on_change') AS step,
         e.is_counter,
         ostrich.rate_seconds(t.unit, t.rate_period) AS rate_s,
         -- A value is stale after twice the heartbeat without a newer one (collector gone without
         -- a gap marker, tag disabled): it is neither held nor interpolated past that.
         e.comp_max * 2 + interval '1 minute' AS stale_after
  FROM ostrich.tag_effective e JOIN ostrich.tag t USING (tag_id)
  WHERE e.tag_id = ANY (p_tags) AND e.data_type <> 'string'
),
pts AS (
  SELECT v.tag_id, v.ts, ostrich.num(v.value_double, v.value_long, v.value_bool) AS val,
         ostrich.is_good(v.quality) AS good, true AS inside
  FROM ostrich.tag_value v
  WHERE v.tag_id = ANY (p_tags) AND v.ts >= p_from AND v.ts < p_to
  UNION ALL
  SELECT t.tag_id, p.ts, p.val, p.good, false
  FROM tags t CROSS JOIN LATERAL (
    SELECT v.ts, ostrich.num(v.value_double, v.value_long, v.value_bool) AS val, ostrich.is_good(v.quality) AS good
    FROM ostrich.tag_value v WHERE v.tag_id = t.tag_id AND v.ts < p_from ORDER BY v.ts DESC LIMIT 1) p
  UNION ALL
  SELECT t.tag_id, n.ts, n.val, n.good, false
  FROM tags t CROSS JOIN LATERAL (
    SELECT v.ts, ostrich.num(v.value_double, v.value_long, v.value_bool) AS val, ostrich.is_good(v.quality) AS good
    FROM ostrich.tag_value v WHERE v.tag_id = t.tag_id AND v.ts >= p_to ORDER BY v.ts LIMIT 1) n
),
seg AS (
  SELECT p.tag_id, p.ts AS t0, p.val AS v0, p.good AND p.val IS NOT NULL AS g0,
         lead(p.ts) OVER w AS t1, lead(p.val) OVER w AS v1, lead(p.good) OVER w AS g1
  FROM pts p WINDOW w AS (PARTITION BY p.tag_id ORDER BY p.ts)
),
seg2 AS (
  SELECT s.*, tg.step,
         NOT tg.step AND s.g0 AND s.t1 IS NOT NULL AND s.g1 AND s.v1 IS NOT NULL
           AND (tg.stale_after IS NULL OR s.t1 - s.t0 <= tg.stale_after) AS interp,
         GREATEST(s.t0, p_from) AS sa,
         LEAST(COALESCE(s.t1, GREATEST(p_now, s.t0)), p_to, s.t0 + tg.stale_after) AS sz
  FROM seg s JOIN tags tg USING (tag_id)
  WHERE s.t0 < p_to
),
piece AS (
  SELECT s.tag_id, b.bs, b.be, s.g0, s.interp, s.t0, s.v0, s.t1, s.v1,
         GREATEST(s.sa, b.bs) AS a, LEAST(s.sz, b.be) AS z
  FROM seg2 s
  CROSS JOIN LATERAL (
    SELECT ls AT TIME ZONE p_tz AS bs, (ls + p_width) AT TIME ZONE p_tz AS be
    FROM generate_series(time_bucket(p_width, s.sa AT TIME ZONE p_tz, p_offset),
                         (s.sz AT TIME ZONE p_tz) - interval '1 microsecond', p_width) ls
  ) b
  WHERE s.sz > s.sa
),
pv AS (
  SELECT p.tag_id, p.bs, p.be, p.g0, extract(epoch FROM p.z - p.a)::double precision AS dur,
         CASE WHEN p.interp THEN p.v0 + (p.v1 - p.v0) * extract(epoch FROM p.a - p.t0) / extract(epoch FROM p.t1 - p.t0) ELSE p.v0 END AS va,
         CASE WHEN p.interp THEN p.v0 + (p.v1 - p.v0) * extract(epoch FROM p.z - p.t0) / extract(epoch FROM p.t1 - p.t0) ELSE p.v0 END AS vz
  FROM piece p WHERE p.z > p.a
),
area AS (
  SELECT pv.tag_id, pv.bs, max(pv.be) AS be,
         sum(pv.dur) FILTER (WHERE pv.g0) AS good_s,
         sum((pv.va + pv.vz) / 2 * pv.dur) FILTER (WHERE pv.g0) AS integral,
         LEAST(min(pv.va) FILTER (WHERE pv.g0), min(pv.vz) FILTER (WHERE pv.g0)) AS mn,
         GREATEST(max(pv.va) FILTER (WHERE pv.g0), max(pv.vz) FILTER (WHERE pv.g0)) AS mx
  FROM pv GROUP BY pv.tag_id, pv.bs
),
goodpts AS (
  SELECT p.tag_id, p.ts, p.val, p.inside, lag(p.val) OVER (PARTITION BY p.tag_id ORDER BY p.ts) AS prev
  FROM (
    SELECT tag_id, ts, val, inside FROM pts WHERE good AND val IS NOT NULL AND inside
    UNION ALL
    SELECT t.tag_id, g.ts, g.val, false
    FROM tags t CROSS JOIN LATERAL (
      SELECT v.ts, ostrich.num(v.value_double, v.value_long, v.value_bool) AS val
      FROM ostrich.tag_value v
      WHERE v.tag_id = t.tag_id AND v.ts < p_from AND ostrich.is_good(v.quality)
        AND ostrich.num(v.value_double, v.value_long, v.value_bool) IS NOT NULL
      ORDER BY v.ts DESC LIMIT 1) g
    WHERE t.is_counter
  ) p
),
samples AS (
  SELECT x.tag_id, ostrich.bucket_of(x.ts, p_width, p_tz, p_offset) AS bs,
         count(*)::integer AS n, count(*) FILTER (WHERE x.good)::integer AS ng
  FROM pts x WHERE x.inside GROUP BY 1, 2
),
goods AS (
  SELECT g.tag_id, ostrich.bucket_of(g.ts, p_width, p_tz, p_offset) AS bs,
         first(g.val, g.ts) AS f, last(g.val, g.ts) AS l,
         sum(CASE WHEN g.prev IS NULL THEN NULL WHEN g.val >= g.prev THEN g.val - g.prev ELSE g.val END) AS d
  FROM goodpts g WHERE g.inside GROUP BY 1, 2
)
SELECT a.tag_id, a.bs, a.be,
       a.integral / NULLIF(a.good_s, 0), a.mn, a.mx, g.f, g.l,
       COALESCE(s.n, 0), COALESCE(s.ng, 0), COALESCE(a.good_s, 0), a.integral,
       CASE WHEN t.is_counter THEN COALESCE(g.d, 0) END,
       CASE WHEN t.is_counter THEN COALESCE(g.d, 0) WHEN t.rate_s IS NOT NULL THEN a.integral / t.rate_s END
FROM area a
JOIN tags t USING (tag_id)
LEFT JOIN samples s ON s.tag_id = a.tag_id AND s.bs = a.bs
LEFT JOIN goods g ON g.tag_id = a.tag_id AND g.bs = a.bs
$$;

-- Combines finer rollups into coarser buckets (hours into days, for example). Every input row
-- must lie inside one output bucket.
CREATE FUNCTION ostrich.compose_rollup(
  p_rows ostrich.calc_1h[], p_width interval, p_tz text DEFAULT 'UTC', p_offset interval DEFAULT '0')
RETURNS TABLE (tag_id integer, bucket timestamptz, bucket_end timestamptz,
               avg double precision, min double precision, max double precision,
               first double precision, last double precision,
               count integer, good_count integer, good_seconds double precision,
               integral double precision, delta double precision, total double precision)
LANGUAGE sql STABLE PARALLEL SAFE AS $$
  SELECT r.tag_id, b, (((b AT TIME ZONE p_tz) + p_width) AT TIME ZONE p_tz),
         sum(r.integral) / NULLIF(sum(r.good_seconds), 0), min(r.min), max(r.max),
         first(r.first, r.bucket) FILTER (WHERE r.first IS NOT NULL),
         last(r.last, r.bucket) FILTER (WHERE r.last IS NOT NULL),
         sum(r.count)::integer, sum(r.good_count)::integer, sum(r.good_seconds), sum(r.integral),
         sum(r.delta), sum(r.total)
  FROM unnest(p_rows) r, LATERAL ostrich.bucket_of(r.bucket, p_width, p_tz, p_offset) b
  GROUP BY r.tag_id, b
$$;

-- Recalculates one level for p_from to p_to (bucket starts), for p_tags or every numeric tag.
-- Used by the rollup job; replaces whatever was there. Returns the rows written.
CREATE FUNCTION ostrich.rollup_refresh(p_level text, p_from timestamptz, p_to timestamptz, p_tags integer[] DEFAULT NULL)
RETURNS bigint LANGUAGE plpgsql AS $$
#variable_conflict use_column
DECLARE
  ids integer[] := COALESCE(p_tags, ARRAY(SELECT tag_id FROM ostrich.tag WHERE data_type <> 'string' ORDER BY tag_id));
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

-- Edits layer ------------------------------------------------------------------------------------
-- One row per version. value NULL means "back to the calculated value". Rows are never changed
-- or deleted: correcting again, reverting or confirming adds a row.
CREATE TABLE ostrich.rollup_edit (
  edit_id    bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  tag_id     integer          NOT NULL REFERENCES ostrich.tag,
  level      text             NOT NULL CHECK (level IN ('1h', '1d')),
  bucket     timestamptz      NOT NULL,
  field      text             NOT NULL CHECK (field IN ('avg', 'min', 'max', 'total')),
  value      double precision,
  kind       text             NOT NULL DEFAULT 'edit' CHECK (kind IN ('edit', 'revert', 'confirm')),
  calc_value double precision,          -- calculated value when the edit was made
  prev_value double precision,          -- reported value it replaced
  reason     text             NOT NULL CHECK (length(btrim(reason)) >= 3),
  edited_by  text             NOT NULL,
  edited_at  timestamptz      NOT NULL DEFAULT now(),
  CHECK ((kind = 'revert') = (value IS NULL))
);
CREATE INDEX rollup_edit_key_idx ON ostrich.rollup_edit (tag_id, level, bucket, field, edit_id DESC);
CREATE INDEX rollup_edit_time_idx ON ostrich.rollup_edit (edited_at);

CREATE FUNCTION ostrich.rollup_edit_is_append_only() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
  RAISE EXCEPTION 'Rollup edit history is append-only: % is not allowed. Add a new version instead.', TG_OP
    USING ERRCODE = 'insufficient_privilege';
END $$;
CREATE TRIGGER rollup_edit_read_only BEFORE UPDATE OR DELETE ON ostrich.rollup_edit
  FOR EACH ROW EXECUTE FUNCTION ostrich.rollup_edit_is_append_only();
CREATE TRIGGER rollup_edit_no_truncate BEFORE TRUNCATE ON ostrich.rollup_edit
  FOR EACH STATEMENT EXECUTE FUNCTION ostrich.rollup_edit_is_append_only();

-- Current version per tag, level, bucket and field.
CREATE VIEW ostrich.rollup_edit_current AS
SELECT DISTINCT ON (tag_id, level, bucket, field) *
FROM ostrich.rollup_edit
ORDER BY tag_id, level, bucket, field, edit_id DESC;

-- Fills in who, the calculated value and the value replaced; refuses buckets that do not exist.
CREATE FUNCTION ostrich.rollup_edit_fill() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, public, ostrich AS $$
DECLARE
  c record;
  cur double precision;
  has_cur boolean;
BEGIN
  NEW.edited_by := COALESCE(NULLIF(current_setting('ostrich.actor', true), ''), session_user);
  NEW.edited_at := now();
  IF NEW.level = '1h' THEN
    SELECT * INTO c FROM ostrich.calc_1h WHERE tag_id = NEW.tag_id AND bucket = NEW.bucket;
  ELSE
    SELECT * INTO c FROM ostrich.calc_1d WHERE tag_id = NEW.tag_id AND bucket = NEW.bucket;
  END IF;
  IF NOT FOUND THEN
    RAISE EXCEPTION 'There is no calculated % rollup for this tag at %', NEW.level, NEW.bucket
      USING ERRCODE = 'foreign_key_violation';
  END IF;
  NEW.calc_value := CASE NEW.field WHEN 'avg' THEN c.avg WHEN 'min' THEN c.min WHEN 'max' THEN c.max ELSE c.total END;
  SELECT value, true INTO cur, has_cur FROM ostrich.rollup_edit
  WHERE tag_id = NEW.tag_id AND level = NEW.level AND bucket = NEW.bucket AND field = NEW.field
  ORDER BY edit_id DESC LIMIT 1;
  NEW.prev_value := CASE WHEN has_cur AND cur IS NOT NULL THEN cur ELSE NEW.calc_value END;
  RETURN NEW;
END $$;
CREATE TRIGGER rollup_edit_fill BEFORE INSERT ON ostrich.rollup_edit
  FOR EACH ROW EXECUTE FUNCTION ostrich.rollup_edit_fill();

-- Reported layer --------------------------------------------------------------------------------
CREATE VIEW ostrich.report_1h AS
SELECT c.tag_id, c.bucket, c.bucket_end,
       COALESCE(e.avg, c.avg) AS avg, COALESCE(e.min, c.min) AS min, COALESCE(e.max, c.max) AS max,
       COALESCE(e.total, c.total) AS total,
       c.first, c.last, c.count, c.good_count, c.good_seconds, c.delta,
       COALESCE(cardinality(e.fields) > 0, false) AS is_edited, e.fields AS edited_fields, e.version,
       c.avg AS calc_avg, c.min AS calc_min, c.max AS calc_max, c.total AS calc_total
FROM ostrich.calc_1h c
LEFT JOIN (
  SELECT x.tag_id, x.bucket,
         max(x.value) FILTER (WHERE x.field = 'avg') AS avg, max(x.value) FILTER (WHERE x.field = 'min') AS min,
         max(x.value) FILTER (WHERE x.field = 'max') AS max, max(x.value) FILTER (WHERE x.field = 'total') AS total,
         array_agg(x.field ORDER BY x.field) FILTER (WHERE x.value IS NOT NULL) AS fields,
         max(x.edit_id) AS version
  FROM ostrich.rollup_edit_current x WHERE x.level = '1h'
  GROUP BY x.tag_id, x.bucket
) e ON e.tag_id = c.tag_id AND e.bucket = c.bucket;

-- Daily totals: a daily edit wins; otherwise edited hourly totals feed the day.
CREATE VIEW ostrich.report_1d AS
SELECT c.tag_id, c.bucket, c.bucket_end,
       COALESCE(e.avg, c.avg) AS avg, COALESCE(e.min, c.min) AS min, COALESCE(e.max, c.max) AS max,
       COALESCE(e.total, COALESCE(c.total, 0) + h.adj, c.total) AS total,
       c.first, c.last, c.count, c.good_count, c.good_seconds, c.delta,
       COALESCE(cardinality(e.fields) > 0, false) OR h.adj IS NOT NULL AS is_edited,
       e.fields AS edited_fields, GREATEST(e.version, h.version) AS version, h.adj IS NOT NULL AS hourly_edits,
       c.avg AS calc_avg, c.min AS calc_min, c.max AS calc_max, c.total AS calc_total
FROM ostrich.calc_1d c
LEFT JOIN (
  SELECT x.tag_id, x.bucket,
         max(x.value) FILTER (WHERE x.field = 'avg') AS avg, max(x.value) FILTER (WHERE x.field = 'min') AS min,
         max(x.value) FILTER (WHERE x.field = 'max') AS max, max(x.value) FILTER (WHERE x.field = 'total') AS total,
         array_agg(x.field ORDER BY x.field) FILTER (WHERE x.value IS NOT NULL) AS fields,
         max(x.edit_id) AS version
  FROM ostrich.rollup_edit_current x WHERE x.level = '1d'
  GROUP BY x.tag_id, x.bucket
) e ON e.tag_id = c.tag_id AND e.bucket = c.bucket
LEFT JOIN LATERAL (
  SELECT sum(x.value - COALESCE(hc.total, 0)) AS adj, max(x.edit_id) AS version
  FROM ostrich.rollup_edit_current x
  LEFT JOIN ostrich.calc_1h hc ON hc.tag_id = x.tag_id AND hc.bucket = x.bucket
  WHERE x.tag_id = c.tag_id AND x.level = '1h' AND x.field = 'total' AND x.value IS NOT NULL
    AND x.bucket >= c.bucket AND x.bucket < c.bucket_end
) h ON true;

-- Views with tag names and units.
CREATE VIEW ostrich.v_report_1h AS
SELECT t.name AS tag, t.unit, r.* FROM ostrich.report_1h r JOIN ostrich.tag t USING (tag_id);
CREATE VIEW ostrich.v_report_1d AS
SELECT t.name AS tag, t.unit, r.* FROM ostrich.report_1d r JOIN ostrich.tag t USING (tag_id);
CREATE VIEW ostrich.v_agg_1m AS
SELECT t.name AS tag, t.unit, c.* FROM ostrich.calc_1m c JOIN ostrich.tag t USING (tag_id);
CREATE VIEW ostrich.v_agg_1h AS
SELECT t.name AS tag, t.unit, c.* FROM ostrich.calc_1h c JOIN ostrich.tag t USING (tag_id);
CREATE VIEW ostrich.v_agg_1d AS
SELECT t.name AS tag, t.unit, c.* FROM ostrich.calc_1d c JOIN ostrich.tag t USING (tag_id);

-- Every version of every edit, with names, for auditors.
CREATE VIEW ostrich.v_rollup_edit AS
SELECT e.edit_id, t.name AS tag, t.unit, e.level, e.bucket, e.field, e.kind, e.value, e.prev_value,
       e.calc_value, e.reason, e.edited_by, e.edited_at
FROM ostrich.rollup_edit e JOIN ostrich.tag t USING (tag_id);

-- Edits in force whose calculated value has changed since (late data arrived, or the tag's
-- settings changed): someone should check the correction still stands.
CREATE VIEW ostrich.rollup_edit_review AS
SELECT x.edit_id, x.tag_id, t.name AS tag, t.unit, x.level, x.bucket, x.field, x.value,
       x.calc_value AS calc_value_then, c.now AS calc_value_now,
       x.edited_by, x.edited_at, x.reason
FROM ostrich.rollup_edit_current x
JOIN ostrich.tag t USING (tag_id)
JOIN LATERAL (
  SELECT CASE x.field WHEN 'avg' THEN h.avg WHEN 'min' THEN h.min WHEN 'max' THEN h.max ELSE h.total END AS now
  FROM ostrich.calc_1h h WHERE x.level = '1h' AND h.tag_id = x.tag_id AND h.bucket = x.bucket
  UNION ALL
  SELECT CASE x.field WHEN 'avg' THEN d.avg WHEN 'min' THEN d.min WHEN 'max' THEN d.max ELSE d.total END
  FROM ostrich.calc_1d d WHERE x.level = '1d' AND d.tag_id = x.tag_id AND d.bucket = x.bucket
) c ON true
WHERE x.value IS NOT NULL
  AND c.now IS DISTINCT FROM x.calc_value
  AND NOT COALESCE(abs(c.now - x.calc_value) <= 1e-9 * GREATEST(1, abs(x.calc_value)), false);

-- Historian functions (tag names in, rows out) ---------------------------------------------------

-- Tag ids for names or old names (aliases), in the order given.
CREATE FUNCTION ostrich.tag_ids(p_names text[]) RETURNS integer[]
LANGUAGE sql STABLE PARALLEL SAFE AS $$
  SELECT COALESCE(array_agg(id ORDER BY ord), '{}')
  FROM unnest(p_names) WITH ORDINALITY n(name, ord)
  CROSS JOIN LATERAL (
    SELECT tag_id AS id FROM ostrich.tag WHERE tag.name = n.name
    UNION ALL SELECT tag_id FROM ostrich.tag_alias a WHERE a.alias = n.name
    LIMIT 1) x
$$;

-- Stored values.
CREATE FUNCTION ostrich.history(p_tags text[], p_from timestamptz, p_to timestamptz)
RETURNS TABLE (tag text, ts timestamptz, value double precision, quality integer, quality_class text)
LANGUAGE sql STABLE PARALLEL SAFE AS $$
  SELECT t.name, v.ts, ostrich.num(v.value_double, v.value_long, v.value_bool), v.quality, ostrich.quality_class(v.quality)
  FROM ostrich.tag_value v JOIN ostrich.tag t USING (tag_id)
  WHERE v.tag_id = ANY (ostrich.tag_ids(p_tags)) AND v.ts >= p_from AND v.ts < p_to
  ORDER BY t.name, v.ts
$$;

-- Values at each p_step from p_from to p_to: interpolated between stored values for analogue
-- tags, held for step tags. good is false where the value before or after is not Good.
CREATE FUNCTION ostrich.interpolated(p_tags text[], p_from timestamptz, p_to timestamptz, p_step interval)
RETURNS TABLE (tag text, ts timestamptz, value double precision, good boolean)
LANGUAGE sql STABLE PARALLEL SAFE AS $$
  WITH tags AS (
    SELECT e.tag_id, e.name,
           COALESCE(e.step, false) OR e.data_type = 'bool' OR (e.data_type = 'long' AND e.log_mode = 'on_change') AS step
    FROM ostrich.tag_effective e WHERE e.tag_id = ANY (ostrich.tag_ids(p_tags)) AND e.data_type <> 'string'
  )
  SELECT t.name, g.at,
         CASE WHEN b.ts IS NULL THEN NULL
              WHEN b.ts = g.at OR t.step OR a.ts IS NULL OR NOT (b.good AND a.good) THEN b.val
              ELSE b.val + (a.val - b.val) * extract(epoch FROM g.at - b.ts) / extract(epoch FROM a.ts - b.ts) END,
         COALESCE(b.good, false) AND (b.ts = g.at OR t.step OR a.ts IS NULL OR a.good)
  FROM tags t
  CROSS JOIN generate_series(p_from, p_to, p_step) g(at)
  LEFT JOIN LATERAL (
    SELECT v.ts, ostrich.num(v.value_double, v.value_long, v.value_bool) AS val, ostrich.is_good(v.quality) AS good
    FROM ostrich.tag_value v WHERE v.tag_id = t.tag_id AND v.ts <= g.at ORDER BY v.ts DESC LIMIT 1) b ON true
  LEFT JOIN LATERAL (
    SELECT v.ts, ostrich.num(v.value_double, v.value_long, v.value_bool) AS val, ostrich.is_good(v.quality) AS good
    FROM ostrich.tag_value v WHERE v.tag_id = t.tag_id AND v.ts > g.at ORDER BY v.ts LIMIT 1) a ON true
  ORDER BY t.name, g.at
$$;

-- Value of each tag at one moment (default now).
CREATE FUNCTION ostrich.snapshot(p_tags text[], p_at timestamptz DEFAULT now())
RETURNS TABLE (tag text, ts timestamptz, value double precision, good boolean)
LANGUAGE sql STABLE PARALLEL SAFE AS $$
  SELECT * FROM ostrich.interpolated(p_tags, p_at, p_at, interval '1 second')
$$;

-- Calculated rollups for any interval (5 min, 1 hour, 1 day, 1 month...) in the site's time
-- zone; daily and longer buckets start at the production-day start. Whole hours already
-- calculated are read from calc_1h; the rest is calculated from raw data.
CREATE FUNCTION ostrich.aggregate(p_tags text[], p_from timestamptz, p_to timestamptz, p_interval interval)
RETURNS TABLE (tag text, bucket timestamptz, bucket_end timestamptz,
               avg double precision, min double precision, max double precision,
               first double precision, last double precision,
               count integer, good_count integer, good_seconds double precision,
               total double precision)
LANGUAGE plpgsql STABLE PARALLEL SAFE AS $$
#variable_conflict use_column
DECLARE
  ids integer[] := ostrich.tag_ids(p_tags);
  tz text := ostrich.site_tz();
  off interval := CASE WHEN p_interval >= interval '1 day' THEN ostrich.day_offset() ELSE interval '0' END;
  h0 timestamptz;
  h1 timestamptz;
  done timestamptz;
  hourly boolean;
BEGIN
  IF p_interval <= interval '0' OR p_to <= p_from THEN RETURN; END IF;
  SELECT done_until INTO done FROM ostrich.rollup_state WHERE level = '1h';
  hourly := p_interval >= interval '1 hour'
            AND (extract(epoch FROM p_interval)::bigint % 3600 = 0 OR date_part('month', p_interval) > 0)
            AND (off = interval '0' OR ostrich.days_from_hours())
            AND done IS NOT NULL;
  IF hourly THEN
    h0 := ostrich.bucket_of(p_from, interval '1 hour', tz);
    IF h0 < p_from THEN h0 := h0 + interval '1 hour'; END IF;
    h1 := LEAST(ostrich.bucket_of(p_to, interval '1 hour', tz), done);
  END IF;
  IF NOT hourly OR h1 <= h0 THEN
    RETURN QUERY
      SELECT t.name, r.bucket, r.bucket_end, r.avg, r.min, r.max, r.first, r.last, r.count, r.good_count, r.good_seconds, r.total
      FROM ostrich.calc_rollup(ids, p_from, p_to, p_interval, tz, off) r JOIN ostrich.tag t USING (tag_id)
      ORDER BY t.name, r.bucket;
    RETURN;
  END IF;
  RETURN QUERY
    WITH parts AS (
      SELECT r.*, now() AS computed_at FROM ostrich.calc_rollup(ids, p_from, h0, interval '1 hour', tz) r
      UNION ALL
      SELECT c.tag_id, c.bucket, c.bucket_end, c.avg, c.min, c.max, c.first, c.last, c.count, c.good_count,
             c.good_seconds, c.integral, c.delta, c.total, c.computed_at
      FROM ostrich.calc_1h c WHERE c.tag_id = ANY (ids) AND c.bucket >= h0 AND c.bucket < h1
      UNION ALL
      SELECT r.*, now() FROM ostrich.calc_rollup(ids, h1, p_to, interval '1 hour', tz) r
    )
    SELECT t.name, x.bucket, x.bucket_end, x.avg, x.min, x.max, x.first, x.last, x.count, x.good_count, x.good_seconds, x.total
    FROM ostrich.compose_rollup(ARRAY(SELECT p::ostrich.calc_1h FROM parts p), p_interval, tz, off) x
    JOIN ostrich.tag t USING (tag_id)
    ORDER BY t.name, x.bucket;
END $$;

-- Total of a tag between two times: counter increase, or the integral of a rate.
CREATE FUNCTION ostrich.totalise(p_tag text, p_from timestamptz, p_to timestamptz) RETURNS double precision
LANGUAGE sql STABLE PARALLEL SAFE AS $$
  SELECT sum(a.total) FROM ostrich.aggregate(ARRAY[p_tag], p_from, p_to, interval '1 hour') a
$$;

-- Reported (or calculated) hourly or daily rollups by tag name.
CREATE FUNCTION ostrich.report(p_tags text[], p_from timestamptz, p_to timestamptz,
                               p_level text DEFAULT '1d', p_layer text DEFAULT 'reported')
RETURNS TABLE (tag text, unit text, bucket timestamptz, bucket_end timestamptz,
               avg double precision, min double precision, max double precision, total double precision,
               first double precision, last double precision, count integer, good_seconds double precision,
               is_edited boolean)
LANGUAGE plpgsql STABLE PARALLEL SAFE AS $$
#variable_conflict use_column
BEGIN
  IF p_level NOT IN ('1h', '1d') THEN RAISE EXCEPTION 'level must be 1h or 1d'; END IF;
  IF p_layer NOT IN ('reported', 'calculated') THEN RAISE EXCEPTION 'layer must be reported or calculated'; END IF;
  RETURN QUERY EXECUTE format(
    'SELECT t.name, t.unit, r.bucket, r.bucket_end, r.avg, r.min, r.max, r.total, r.first, r.last, r.count, r.good_seconds, %s
     FROM ostrich.%I r JOIN ostrich.tag t USING (tag_id)
     WHERE r.tag_id = ANY (ostrich.tag_ids($1)) AND r.bucket >= $2 AND r.bucket < $3
     ORDER BY t.name, r.bucket',
    CASE p_layer WHEN 'reported' THEN 'r.is_edited' ELSE 'false' END,
    CASE p_layer WHEN 'reported' THEN 'report_' ELSE 'calc_' END || p_level)
  USING p_tags, p_from, p_to;
END $$;

-- Privileges -------------------------------------------------------------------------------------
GRANT SELECT ON ostrich.calc_1m, ostrich.calc_1h, ostrich.calc_1d, ostrich.rollup_state, ostrich.rollup_dirty,
      ostrich.rollup_edit, ostrich.rollup_edit_current, ostrich.report_1h, ostrich.report_1d,
      ostrich.v_report_1h, ostrich.v_report_1d, ostrich.v_agg_1m, ostrich.v_agg_1h, ostrich.v_agg_1d,
      ostrich.v_rollup_edit, ostrich.rollup_edit_review TO ostrich_viewer;
GRANT EXECUTE ON ALL FUNCTIONS IN SCHEMA ostrich TO ostrich_viewer;
REVOKE EXECUTE ON FUNCTION ostrich.mark_dirty(integer[], timestamptz, timestamptz) FROM PUBLIC, ostrich_viewer;
GRANT EXECUTE ON FUNCTION ostrich.mark_dirty(integer[], timestamptz, timestamptz) TO ostrich_engineer, ostrich_collector;
-- Only Rollup editors add edit versions; nobody may update or delete them.
GRANT INSERT ON ostrich.rollup_edit TO ostrich_rollup_editor;
-- The rollup job.
GRANT INSERT, UPDATE, DELETE ON ostrich.calc_1m, ostrich.calc_1h, ostrich.calc_1d, ostrich.rollup_state,
      ostrich.rollup_dirty TO ostrich_service;
GRANT INSERT ON ostrich.rollup_dirty TO ostrich_collector;
GRANT SELECT ON ostrich.rollup_state TO ostrich_collector;

-- A change to how a tag is rolled up (counter, step, rate unit, ...) recalculates its rollups.
CREATE FUNCTION ostrich.tag_rollup_settings_changed() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, public, ostrich AS $$
DECLARE first_ts timestamptz;
BEGIN
  IF (OLD.is_counter, OLD.step, OLD.rate_period, OLD.unit, OLD.signal_type, OLD.data_type, OLD.log_mode)
     IS DISTINCT FROM (NEW.is_counter, NEW.step, NEW.rate_period, NEW.unit, NEW.signal_type, NEW.data_type, NEW.log_mode) THEN
    SELECT ts INTO first_ts FROM ostrich.tag_value WHERE tag_id = NEW.tag_id ORDER BY ts LIMIT 1;
    IF first_ts IS NOT NULL THEN
      PERFORM ostrich.mark_dirty(ARRAY[NEW.tag_id], first_ts, now());
    END IF;
  END IF;
  RETURN NULL;
END $$;
CREATE TRIGGER tag_rollup_settings AFTER UPDATE ON ostrich.tag
  FOR EACH ROW EXECUTE FUNCTION ostrich.tag_rollup_settings_changed();

-- Recalculates rollups from p_from on: for some tags (p_tags), or for every tag (NULL), in
-- which case the rollup job rewinds and works forward again. Recorded in the audit log.
CREATE FUNCTION ostrich.request_recalc(p_tags integer[], p_from timestamptz, p_levels text[] DEFAULT ARRAY['1m', '1h', '1d'])
RETURNS void LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, public, ostrich AS $$
DECLARE
  tz text := ostrich.site_tz();
BEGIN
  p_from := GREATEST(p_from, (SELECT ts FROM ostrich.tag_value ORDER BY ts LIMIT 1));
  IF p_from IS NULL THEN RETURN; END IF;
  IF p_tags IS NULL THEN
    UPDATE ostrich.rollup_state
    SET done_until = LEAST(done_until, CASE level
                         WHEN '1m' THEN date_trunc('minute', p_from)
                         WHEN '1h' THEN ostrich.bucket_of(p_from, interval '1 hour', tz)
                         ELSE ostrich.bucket_of(p_from, interval '1 day', tz, ostrich.day_offset()) END),
        updated_at = now()
    WHERE level = ANY (p_levels) AND done_until IS NOT NULL;
  ELSE
    PERFORM ostrich.mark_dirty(p_tags, p_from, now());
  END IF;
  INSERT INTO ostrich.audit_log (actor, action, entity, entity_key, new_value)
  VALUES (COALESCE(NULLIF(current_setting('ostrich.actor', true), ''), session_user), 'RECALCULATE', 'rollups',
          CASE WHEN p_tags IS NULL THEN 'all tags' ELSE cardinality(p_tags) || ' tag(s)' END,
          jsonb_build_object('tags', p_tags, 'from', p_from, 'levels', p_levels));
END $$;
REVOKE EXECUTE ON FUNCTION ostrich.request_recalc(integer[], timestamptz, text[]) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION ostrich.request_recalc(integer[], timestamptz, text[]) TO ostrich_engineer, ostrich_admin;
