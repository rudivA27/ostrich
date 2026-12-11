-- 0011: remote SQL clients (Ignition, Power BI, Python on other PCs).
-- Personal SQL logins join the group role ostrich_sql_login. pg_hba.conf lets only that group
-- connect from the network (installer option /SQLCLIENTS, Set-OstrichSqlAccess.ps1), so the
-- server's own login, the backup login and postgres stay local-only.

DO $$
BEGIN
  IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'ostrich_sql_login') THEN
    CREATE ROLE ostrich_sql_login NOLOGIN;
  END IF;
END $$;
COMMENT ON ROLE ostrich_sql_login IS 'Personal read-only Ostrich SQL logins; pg_hba.conf allows remote connections for this group only';

-- Existing personal logins join the group.
DO $$
DECLARE l text;
BEGIN
  FOR l IN SELECT u.sql_login FROM ostrich.app_user u JOIN pg_roles r ON r.rolname = u.sql_login LOOP
    EXECUTE format('GRANT ostrich_sql_login TO %I', l);
  END LOOP;
END $$;

CREATE OR REPLACE FUNCTION ostrich.set_sql_password(p_user_id integer, p_password text) RETURNS text
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, public, ostrich AS $$
DECLARE
  u ostrich.app_user;
  login text;
BEGIN
  SELECT * INTO u FROM ostrich.app_user WHERE user_id = p_user_id;
  IF NOT FOUND OR NOT u.enabled THEN RAISE EXCEPTION 'No such active user'; END IF;
  IF NOT (u.roles && ARRAY['Analyst','RollupEditor','Engineer','Administrator']) THEN
    RAISE EXCEPTION 'SQL access needs the Analyst role or higher' USING ERRCODE = 'insufficient_privilege';
  END IF;
  IF length(p_password) < 10 THEN RAISE EXCEPTION 'The password must have at least 10 characters'; END IF;
  login := COALESCE(u.sql_login, lower(u.username));
  IF u.sql_login IS NULL THEN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = login) THEN
      RAISE EXCEPTION 'A database role named "%" already exists. Ask an administrator to rename the user.', login
        USING ERRCODE = 'unique_violation';
    END IF;
    EXECUTE format('CREATE ROLE %I LOGIN PASSWORD %L IN ROLE ostrich_analyst, ostrich_sql_login', login, p_password);
    EXECUTE format('COMMENT ON ROLE %I IS %L', login, 'Ostrich read-only SQL login for user ' || u.username);
    EXECUTE format('ALTER ROLE %I SET search_path = ostrich, public', login);
    EXECUTE format('ALTER ROLE %I SET default_transaction_read_only = on', login);
    EXECUTE format('GRANT CONNECT ON DATABASE %I TO %I', current_database(), login);
    UPDATE ostrich.app_user SET sql_login = login WHERE user_id = p_user_id;
  ELSE
    EXECUTE format('ALTER ROLE %I LOGIN PASSWORD %L', login, p_password);
    EXECUTE format('GRANT ostrich_sql_login TO %I', login);
  END IF;
  INSERT INTO ostrich.audit_log (actor, action, entity, entity_key, new_value)
  VALUES (COALESCE(NULLIF(current_setting('ostrich.actor', true), ''), session_user), 'SQL_PASSWORD', 'sql_login', login,
          jsonb_build_object('user', u.username));
  RETURN login;
END $$;
REVOKE EXECUTE ON FUNCTION ostrich.set_sql_password(integer, text) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION ostrich.set_sql_password(integer, text) TO ostrich_service;

-- Where remote SQL clients may connect from, as set by the installer (shown on the Account page).
INSERT INTO ostrich.instance_setting (key, value, description) VALUES
  ('sql.remote_clients', '""', 'Addresses allowed to connect to PostgreSQL with personal SQL logins (set by the installer, /SQLCLIENTS)')
ON CONFLICT (key) DO NOTHING;

-- Raw values in the shape trend tools expect (Ignition Easy Chart database pens, Grafana):
-- one row per stored value, time column t_stamp, filter on tag.
CREATE VIEW ostrich.v_trend AS
SELECT t.name AS tag, v.ts AS t_stamp,
       ostrich.num(v.value_double, v.value_long, v.value_bool) AS value,
       ostrich.is_good(v.quality) AS good
FROM ostrich.tag_value v
JOIN ostrich.tag t USING (tag_id);
GRANT SELECT ON ostrich.v_trend TO ostrich_viewer;
