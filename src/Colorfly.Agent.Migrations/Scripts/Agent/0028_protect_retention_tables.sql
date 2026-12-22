-- Row-level security for the tenant tables of 0027 (FR-SEC-009, DATA-003; E15 section 3.7). On a new database 0027
-- runs after 0026, so its tables join the policy here. sec.protect_tenant_table adds only the predicates that are
-- missing, so the script can run again.
EXEC sec.protect_tenant_table N'app.erased_user';
GO
