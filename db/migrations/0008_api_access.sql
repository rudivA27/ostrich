-- 0008: API keys for integrations (ERP, reporting servers, scripts) and personal read-only
-- database logins for SQL, Python, Excel and Power BI.

CREATE TABLE ostrich.api_key (
  key_id       integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  name         text NOT NULL UNIQUE CHECK (length(btrim(name)) >= 2),
  prefix       text NOT NULL,                 -- first characters, to recognise a key
  key_hash     bytea NOT NULL UNIQUE,         -- SHA-256 of the key; the key itself is never stored
  role         text NOT NULL CHECK (role IN ('Viewer','Analyst','RollupEditor','Engineer')),
  created_by   text NOT NULL,
  created_at   timestamptz NOT NULL DEFAULT now(),
  last_used_at timestamptz,
  revoked_at   timestamptz
);
CREATE TRIGGER api_key_audit AFTER INSERT OR DELETE ON ostrich.api_key
  FOR EACH ROW EXECUTE FUNCTION ostrich.audit_trigger('name');
CREATE TRIGGER api_key_audit_upd AFTER UPDATE OF name, role, revoked_at ON ostrich.api_key
  FOR EACH ROW EXECUTE FUNCTION ostrich.audit_trigger('name');
REVOKE ALL ON ostrich.api_key FROM ostrich_viewer;
GRANT SELECT, INSERT, UPDATE ON ostrich.api_key TO ostrich_admin;

-- Personal database login (read-only, member of ostrich_analyst) for each user who asks for one.
ALTER TABLE ostrich.app_user ADD COLUMN sql_login text UNIQUE;

-- Creates the user's login, or sets its password and enables it. Only for users with the
-- Analyst role or higher. Runs as the migration owner, so the Ostrich server's own login
-- needs no CREATEROLE right.
CREATE FUNCTION ostrich.set_sql_password(p_user_id integer, p_password text) RETURNS text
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
    EXECUTE format('CREATE ROLE %I LOGIN PASSWORD %L IN ROLE ostrich_analyst', login, p_password);
    EXECUTE format('COMMENT ON ROLE %I IS %L', login, 'Ostrich read-only SQL login for user ' || u.username);
    EXECUTE format('ALTER ROLE %I SET search_path = ostrich, public', login);
    EXECUTE format('ALTER ROLE %I SET default_transaction_read_only = on', login);
    EXECUTE format('GRANT CONNECT ON DATABASE %I TO %I', current_database(), login);
    UPDATE ostrich.app_user SET sql_login = login WHERE user_id = p_user_id;
  ELSE
    EXECUTE format('ALTER ROLE %I LOGIN PASSWORD %L', login, p_password);
  END IF;
  INSERT INTO ostrich.audit_log (actor, action, entity, entity_key, new_value)
  VALUES (COALESCE(NULLIF(current_setting('ostrich.actor', true), ''), session_user), 'SQL_PASSWORD', 'sql_login', login,
          jsonb_build_object('user', u.username));
  RETURN login;
END $$;

-- Turns the login off (it stays, so its grants and history remain).
CREATE FUNCTION ostrich.disable_sql_login(p_user_id integer) RETURNS void
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, public, ostrich AS $$
DECLARE login text;
BEGIN
  SELECT sql_login INTO login FROM ostrich.app_user WHERE user_id = p_user_id;
  IF login IS NOT NULL AND EXISTS (SELECT 1 FROM pg_roles WHERE rolname = login) THEN
    EXECUTE format('ALTER ROLE %I NOLOGIN', login);
  END IF;
END $$;

-- A user who is disabled, deleted or loses the Analyst role loses database access too.
CREATE FUNCTION ostrich.app_user_sql_login_sync() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, public, ostrich AS $$
BEGIN
  IF OLD.sql_login IS NOT NULL AND (TG_OP = 'DELETE' OR NOT NEW.enabled
     OR NOT (NEW.roles && ARRAY['Analyst','RollupEditor','Engineer','Administrator'])) THEN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = OLD.sql_login) THEN
      EXECUTE format('ALTER ROLE %I NOLOGIN', OLD.sql_login);
    END IF;
  END IF;
  RETURN NULL;
END $$;
CREATE TRIGGER app_user_sql_login AFTER UPDATE OR DELETE ON ostrich.app_user
  FOR EACH ROW EXECUTE FUNCTION ostrich.app_user_sql_login_sync();

REVOKE EXECUTE ON FUNCTION ostrich.set_sql_password(integer, text), ostrich.disable_sql_login(integer) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION ostrich.set_sql_password(integer, text), ostrich.disable_sql_login(integer) TO ostrich_service;
