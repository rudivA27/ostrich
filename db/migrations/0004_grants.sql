-- 0004: privileges for the group roles. Raw data gets no UPDATE or DELETE
-- grants for anyone; the triggers in 0003 also block the table owner.

GRANT USAGE ON SCHEMA ostrich TO ostrich_collector, ostrich_viewer, ostrich_service;

-- Read access for every human role (viewer and up).
GRANT SELECT ON ALL TABLES IN SCHEMA ostrich TO ostrich_viewer;
GRANT EXECUTE ON FUNCTION ostrich.quality_class(integer) TO ostrich_viewer, ostrich_collector, ostrich_service;

-- Engineers manage configuration.
GRANT INSERT, UPDATE, DELETE ON ostrich.tag, ostrich.tag_alias, ostrich.source,
      ostrich.signal_type, ostrich.collector TO ostrich_engineer;
-- Admins manage instance settings.
GRANT INSERT, UPDATE ON ostrich.instance_setting TO ostrich_admin;

-- Collectors: insert raw values, read their configuration, report health.
GRANT SELECT ON ostrich.tag, ostrich.tag_effective, ostrich.source, ostrich.signal_type,
      ostrich.collector, ostrich.instance_setting TO ostrich_collector;
GRANT INSERT ON ostrich.tag_value, ostrich.tag_value_text TO ostrich_collector;
GRANT SELECT (tag_id, ts) ON ostrich.tag_value, ostrich.tag_value_text TO ostrich_collector; -- needed for ON CONFLICT
GRANT INSERT, UPDATE ON ostrich.collector_status TO ostrich_collector;
GRANT SELECT ON ostrich.collector_status TO ostrich_collector;

-- The Ostrich server's services act on behalf of signed-in users.
GRANT ostrich_admin TO ostrich_service;
GRANT INSERT ON ostrich.tag_value, ostrich.tag_value_text TO ostrich_service; -- calculated tags

-- Nobody but the audit trigger writes the audit log.
REVOKE INSERT, UPDATE, DELETE, TRUNCATE ON ostrich.audit_log FROM PUBLIC;
