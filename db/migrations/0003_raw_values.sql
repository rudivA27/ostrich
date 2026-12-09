-- 0003: raw value hypertables. Raw data is kept forever and is read-only
-- after insert.

CREATE TABLE ostrich.tag_value (
  tag_id       integer          NOT NULL,
  ts           timestamptz      NOT NULL,   -- OPC UA SourceTimestamp
  value_double double precision,
  value_long   bigint,
  value_bool   boolean,
  quality      integer          NOT NULL,   -- OPC UA StatusCode (32-bit, stored as signed int)
  server_ts    timestamptz,                 -- OPC UA ServerTimestamp
  PRIMARY KEY (tag_id, ts)
);
SELECT create_hypertable('ostrich.tag_value', by_range('ts', INTERVAL '1 day'));

-- String values (batch ids, recipe names) are kept apart so they do not
-- bloat the numeric table.
CREATE TABLE ostrich.tag_value_text (
  tag_id     integer     NOT NULL,
  ts         timestamptz NOT NULL,
  value_text text,
  quality    integer     NOT NULL,
  server_ts  timestamptz,
  PRIMARY KEY (tag_id, ts)
);
SELECT create_hypertable('ostrich.tag_value_text', by_range('ts', INTERVAL '7 days'));

-- Block UPDATE, DELETE and TRUNCATE on raw data for everyone.
CREATE FUNCTION ostrich.raw_is_read_only() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
  RAISE EXCEPTION 'Raw historian data is read-only: % on % is not allowed', TG_OP, TG_TABLE_NAME
    USING ERRCODE = 'insufficient_privilege';
END $$;

CREATE TRIGGER tag_value_read_only BEFORE UPDATE OR DELETE ON ostrich.tag_value
  FOR EACH ROW EXECUTE FUNCTION ostrich.raw_is_read_only();
CREATE TRIGGER tag_value_no_truncate BEFORE TRUNCATE ON ostrich.tag_value
  FOR EACH STATEMENT EXECUTE FUNCTION ostrich.raw_is_read_only();
CREATE TRIGGER tag_value_text_read_only BEFORE UPDATE OR DELETE ON ostrich.tag_value_text
  FOR EACH ROW EXECUTE FUNCTION ostrich.raw_is_read_only();
CREATE TRIGGER tag_value_text_no_truncate BEFORE TRUNCATE ON ostrich.tag_value_text
  FOR EACH STATEMENT EXECUTE FUNCTION ostrich.raw_is_read_only();

-- OPC UA status code severity: the top two bits. 00 = Good, 01 = Uncertain, 1x = Bad.
CREATE FUNCTION ostrich.quality_class(code integer) RETURNS text
LANGUAGE sql IMMUTABLE PARALLEL SAFE AS $$
  SELECT CASE (code >> 30) & 3 WHEN 0 THEN 'Good' WHEN 1 THEN 'Uncertain' ELSE 'Bad' END
$$;

-- Lossless compression of chunks older than storage.compress_after (default 1 day).
ALTER TABLE ostrich.tag_value SET (
  timescaledb.compress,
  timescaledb.compress_segmentby = 'tag_id',
  timescaledb.compress_orderby   = 'ts'
);
SELECT add_compression_policy('ostrich.tag_value', INTERVAL '1 day', if_not_exists => true);

ALTER TABLE ostrich.tag_value_text SET (
  timescaledb.compress,
  timescaledb.compress_segmentby = 'tag_id',
  timescaledb.compress_orderby   = 'ts'
);
SELECT add_compression_policy('ostrich.tag_value_text', INTERVAL '7 days', if_not_exists => true);

-- Readable view: names, units and quality class instead of ids and codes.
CREATE VIEW ostrich.v_value AS
SELECT t.name AS tag, v.ts,
       COALESCE(v.value_double, v.value_long::double precision,
                CASE WHEN v.value_bool THEN 1.0 WHEN NOT v.value_bool THEN 0.0 END) AS value,
       v.value_double, v.value_long, v.value_bool,
       t.unit, v.quality, ostrich.quality_class(v.quality) AS quality_class, v.server_ts
FROM ostrich.tag_value v
JOIN ostrich.tag t USING (tag_id);
