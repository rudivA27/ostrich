-- 0005: local user accounts for the configuration UI, plus audit of collectors.
-- Roles (hierarchy is enforced by the server, not by PostgreSQL roles):
--   Viewer, Analyst, RollupEditor, Engineer, Administrator.

CREATE TABLE ostrich.app_user (
  user_id        integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  username       text NOT NULL CHECK (username ~ '^[A-Za-z0-9._@-]{2,64}$'),
  display_name   text,
  email          text,
  password_hash  text NOT NULL,            -- ASP.NET Core Identity PBKDF2 hash
  roles          text[] NOT NULL DEFAULT '{Viewer}'
                 CHECK (roles <@ ARRAY['Viewer','Analyst','RollupEditor','Engineer','Administrator']),
  enabled        boolean NOT NULL DEFAULT true,
  must_change_password boolean NOT NULL DEFAULT false,
  last_login_at  timestamptz,
  created_at     timestamptz NOT NULL DEFAULT now(),
  updated_at     timestamptz NOT NULL DEFAULT now()
);
CREATE UNIQUE INDEX app_user_username_idx ON ostrich.app_user (lower(username));

-- Audit user changes without ever copying password hashes into the log.
CREATE FUNCTION ostrich.audit_user_trigger() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, ostrich AS $$
DECLARE
  o jsonb := CASE WHEN TG_OP <> 'INSERT' THEN to_jsonb(OLD) - 'password_hash' END;
  n jsonb := CASE WHEN TG_OP <> 'DELETE' THEN to_jsonb(NEW) - 'password_hash' END;
BEGIN
  -- Logins only touch last_login_at; do not fill the audit log with them.
  IF TG_OP = 'UPDATE' AND (o - 'last_login_at' - 'updated_at') = (n - 'last_login_at' - 'updated_at')
     AND OLD.password_hash = NEW.password_hash THEN
    RETURN NULL;
  END IF;
  IF TG_OP = 'UPDATE' AND OLD.password_hash <> NEW.password_hash THEN
    n := n || '{"password_changed": true}';
  END IF;
  INSERT INTO ostrich.audit_log (actor, action, entity, entity_key, old_value, new_value)
  VALUES (COALESCE(NULLIF(current_setting('ostrich.actor', true), ''), session_user),
          TG_OP, TG_TABLE_NAME, COALESCE(n, o) ->> 'username', o, n);
  RETURN NULL;
END $$;

CREATE TRIGGER app_user_audit AFTER INSERT OR UPDATE OR DELETE ON ostrich.app_user
  FOR EACH ROW EXECUTE FUNCTION ostrich.audit_user_trigger();
CREATE TRIGGER app_user_touch BEFORE UPDATE ON ostrich.app_user
  FOR EACH ROW EXECUTE FUNCTION ostrich.touch_updated_at();

CREATE TRIGGER collector_audit AFTER INSERT OR UPDATE OR DELETE ON ostrich.collector
  FOR EACH ROW EXECUTE FUNCTION ostrich.audit_trigger('collector_id');

-- Licence tier shown in the UI (Small 5,000 / Medium 10,000 / Unlimited tags).
INSERT INTO ostrich.instance_setting (key, value, description) VALUES
  ('licence.tier', '"Unlimited"', 'Licence tier: Small (5,000 tags), Medium (10,000 tags) or Unlimited')
ON CONFLICT (key) DO NOTHING;

-- Only administrators (and the Ostrich server acting for them) see accounts.
REVOKE ALL ON ostrich.app_user FROM ostrich_viewer;
GRANT SELECT, INSERT, UPDATE, DELETE ON ostrich.app_user TO ostrich_admin;
GRANT DELETE ON ostrich.instance_setting TO ostrich_admin;
