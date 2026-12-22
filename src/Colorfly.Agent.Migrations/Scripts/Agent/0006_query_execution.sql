-- One row per query on a tenant database, also for attempts of the model that the
-- guard or the dry run rejected (E07 section 6). Times are UTC. Parameters with
-- personal data and the codes of the row scope are stored as "[sensitive]".
CREATE TABLE app.query_execution
(
    exec_id             uniqueidentifier NOT NULL CONSTRAINT PK_query_execution PRIMARY KEY,
    run_id              nvarchar(64)  COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT FK_query_execution_run REFERENCES app.run (run_id),
    tenant_id           uniqueidentifier NOT NULL,
    tier                tinyint       NULL CONSTRAINT CK_query_execution_tier CHECK (tier BETWEEN 1 AND 3),
    purpose             varchar(10)   NOT NULL CONSTRAINT CK_query_execution_purpose CHECK (purpose IN ('chat', 'export', 'schedule', 'lookup', 'validate')),
    attempt_no          tinyint       NOT NULL,
    object_or_sql       nvarchar(max) NOT NULL,
    raw_sql             nvarchar(max) NULL,
    sql_sha256          char(64)      NOT NULL,
    params_json         nvarchar(max) NOT NULL CONSTRAINT CK_query_execution_params CHECK (ISJSON(params_json) = 1),
    guard_result_json   nvarchar(max) NULL CONSTRAINT CK_query_execution_guard CHECK (ISJSON(guard_result_json) = 1),
    dry_run_result_json nvarchar(max) NULL CONSTRAINT CK_query_execution_dry_run CHECK (ISJSON(dry_run_result_json) = 1),
    cost_limit          int           NULL,
    rows                int           NULL,
    truncated           bit           NULL,
    duration_ms         int           NOT NULL,
    error_code          varchar(40)   NULL,
    sql_error_number    int           NULL,
    scope_fingerprint   char(64)      NULL,
    started_at          datetime2(3)  NOT NULL
);

CREATE INDEX IX_query_execution_run ON app.query_execution (run_id);
GO

-- Which rows the user could see when the result was made (BR-SEC-E15-23).
ALTER TABLE app.result_set ADD scope_fingerprint char(64) NULL;
GO
