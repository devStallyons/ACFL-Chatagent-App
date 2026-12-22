-- One record per run, written when it ends (E13 section 6, FR-AUD-001). Append-only by
-- ledger like audit.audit_event. Columns are null where they do not apply to the run.
-- Never in here: prompts and answers of the model, result rows, secrets. Personal
-- data in the question is masked (BR-AUD-E13-08, 09).
CREATE TABLE audit.audit_run
(
    audit_id              varchar(30)      NOT NULL CONSTRAINT PK_audit_run PRIMARY KEY,
    run_id                nvarchar(64)     COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT UQ_audit_run_run UNIQUE,
    thread_id             nvarchar(64)     COLLATE Latin1_General_100_BIN2 NOT NULL,
    tenant_id             uniqueidentifier NOT NULL,
    user_id               nvarchar(128)    COLLATE Latin1_General_100_BIN2 NOT NULL,
    role                  varchar(16)      NOT NULL,
    user_assertion        varchar(12)      NOT NULL CONSTRAINT CK_audit_run_assertion CHECK (user_assertion IN ('app', 'schedule', 'token')),
    client                varchar(48)      NOT NULL,
    started_at_utc        datetime2(3)     NOT NULL,
    ended_at_utc          datetime2(3)     NOT NULL,
    question_masked       nvarchar(2000)   NOT NULL,
    input_mode            varchar(8)       NOT NULL,
    transcription_id      nvarchar(64)     NULL,
    tier                  tinyint          NULL,
    catalogue_version     varchar(64)      NOT NULL,
    prompt_version        varchar(64)      NOT NULL,
    tool_schema_version   varchar(64)      NOT NULL,
    build_sha             char(40)         NOT NULL,
    report_id             nvarchar(100)    NULL,
    metric_spec_json      nvarchar(max)    NULL CONSTRAINT CK_audit_run_spec CHECK (ISJSON(metric_spec_json) = 1),
    params_json           nvarchar(max)    NULL CONSTRAINT CK_audit_run_params CHECK (ISJSON(params_json) = 1),
    final_sql             nvarchar(max)    NULL,
    guard_outcome         varchar(16)      NULL CONSTRAINT CK_audit_run_guard CHECK (guard_outcome IN ('accepted', 'rejected')),
    guard_reasons_json    nvarchar(max)    NULL CONSTRAINT CK_audit_run_reasons CHECK (ISJSON(guard_reasons_json) = 1),
    dry_run_result        varchar(16)      NULL CONSTRAINT CK_audit_run_dry_run CHECK (dry_run_result IN ('passed', 'failed')),
    sql_attempts          tinyint          NOT NULL,
    rows_returned         int              NULL,
    truncated             bit              NULL,
    stage_durations_json  nvarchar(1000)   NULL CONSTRAINT CK_audit_run_stages CHECK (ISJSON(stage_durations_json) = 1),
    llm_calls             smallint         NOT NULL,
    tokens_in             int              NOT NULL,
    tokens_cache_read     int              NOT NULL,
    tokens_cache_write    int              NOT NULL,
    tokens_out            int              NOT NULL,
    cost_usd              decimal(12, 6)   NOT NULL,
    model_id              varchar(40)      NULL,
    outcome               varchar(12)      NOT NULL CONSTRAINT CK_audit_run_outcome
        CHECK (outcome IN ('answered', 'clarified', 'refused', 'proposed', 'error', 'cancelled')),
    error_code            varchar(40)      NULL,
    end_reason            varchar(16)      NULL,
    refusal_category      varchar(40)      NULL,
    deliveries_json       nvarchar(max)    NULL CONSTRAINT CK_audit_run_deliveries CHECK (ISJSON(deliveries_json) = 1),
    scope_fingerprint     char(64)         NULL,
    scope_dealer_count    int              NULL,
    secret_slot           varchar(8)       NULL,
    instance_id           varchar(64)      NOT NULL,
    trace_id              char(32)         NULL,
    prev_hash             binary(32)       NULL,
    row_hash              binary(32)       NULL
)
WITH (LEDGER = ON (APPEND_ONLY = ON));
GO

CREATE INDEX IX_audit_run_tenant ON audit.audit_run (tenant_id, started_at_utc);
GO
