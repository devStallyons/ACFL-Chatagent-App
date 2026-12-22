-- Evaluations of the agent with a golden set (E14 sections 3.5 and 6). Times are UTC.
--
-- model is 'stand-in' when a script played the model: such a run says nothing about
-- the agent, and it never passes the gate nor becomes a baseline.
CREATE TABLE app.eval_run
(
    eval_run_id       uniqueidentifier NOT NULL CONSTRAINT PK_eval_run PRIMARY KEY,
    set_version       nvarchar(40)     COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT FK_eval_run_set REFERENCES app.golden_set_version (set_version),
    set_sha256        char(64)         NOT NULL,
    tenant_id         uniqueidentifier NOT NULL,
    model             varchar(40)      NOT NULL,
    git_sha           char(40)         NOT NULL,
    prompt_version    varchar(64)      NOT NULL,
    tool_version      varchar(64)      NOT NULL,
    catalogue_version varchar(64)      NOT NULL,
    repetitions       tinyint          NOT NULL CONSTRAINT CK_eval_run_repetitions CHECK (repetitions BETWEEN 1 AND 5),
    gate              bit              NOT NULL,
    filter_json       nvarchar(max)    NULL CONSTRAINT CK_eval_run_filter CHECK (ISJSON(filter_json) = 1),
    max_cost_usd      decimal(10, 2)   NULL,
    status            varchar(12)      NOT NULL CONSTRAINT CK_eval_run_status CHECK (status IN ('Queued', 'Running', 'Completed', 'Invalid', 'Error', 'Cancelled')),
    stop_reason       varchar(20)      NULL CONSTRAINT CK_eval_run_stop CHECK (stop_reason IN ('cost_limit', 'cancelled', 'infrastructure', 'invalid', 'lost')),
    gate_result       varchar(12)      NULL CONSTRAINT CK_eval_run_gate_result CHECK (gate_result IN ('Passed', 'Blocked', 'NotEvaluated')),
    metrics_json      nvarchar(max)    NULL CONSTRAINT CK_eval_run_metrics CHECK (ISJSON(metrics_json) = 1),
    cost_usd          decimal(12, 6)   NOT NULL CONSTRAINT DF_eval_run_cost DEFAULT 0,
    baseline_run_id   uniqueidentifier NULL CONSTRAINT FK_eval_run_baseline REFERENCES app.eval_run (eval_run_id),
    triggered_by      nvarchar(128)    NOT NULL,
    instance_id       varchar(64)      NOT NULL,
    started_at        datetime2(3)     NOT NULL,
    finished_at       datetime2(3)     NULL,
    accepted_at       datetime2(3)     NULL,
    accepted_by       nvarchar(128)    NULL,
    is_baseline       bit              NOT NULL CONSTRAINT DF_eval_run_baseline DEFAULT 0,
    CONSTRAINT CK_eval_run_stand_in CHECK (model <> 'stand-in' OR (accepted_at IS NULL AND (gate_result IS NULL OR gate_result <> 'Passed')))
);

-- One gate run per tenant at a time, and one baseline per set version (BR-ADM-E14-14).
CREATE UNIQUE INDEX UX_eval_run_gate ON app.eval_run (tenant_id) WHERE status = 'Running' AND gate = 1;
CREATE UNIQUE INDEX UX_eval_run_accepted ON app.eval_run (set_version) WHERE is_baseline = 1;
CREATE INDEX IX_eval_run_tenant ON app.eval_run (tenant_id, started_at);
GO

-- diff_summary has counts and keys, never the rows: those are encrypted in the result
-- store of run_id. There is no foreign key to app.run, whose rows are kept less long.
CREATE TABLE app.eval_result
(
    eval_run_id        uniqueidentifier NOT NULL CONSTRAINT FK_eval_result_run REFERENCES app.eval_run (eval_run_id),
    question_id        nvarchar(40)     COLLATE Latin1_General_100_BIN2 NOT NULL,
    repetition         tinyint          NOT NULL,
    outcome            varchar(12)      NOT NULL,
    error_code         varchar(40)      NULL,
    infra_error        bit              NOT NULL,
    actual_tier        tinyint          NULL,
    tier_match         bit              NULL,
    passed             bit              NOT NULL,
    failure_reason     varchar(24)      NULL CONSTRAINT CK_eval_result_reason CHECK (failure_reason IN
        ('wrong_result', 'missing_columns', 'truncated', 'not_clarified', 'not_refused', 'unexpected_side_effect', 'error', 'invalid_reference')),
    diff_summary       nvarchar(2000)   NULL,
    tokens_in          int              NOT NULL,
    tokens_cache_read  int              NOT NULL,
    tokens_cache_write int              NOT NULL,
    tokens_out         int              NOT NULL,
    cost_usd           decimal(10, 5)   NOT NULL,
    first_text_ms      int              NULL,
    total_ms           int              NOT NULL,
    run_id             nvarchar(64)     COLLATE Latin1_General_100_BIN2 NULL,
    CONSTRAINT PK_eval_result PRIMARY KEY (eval_run_id, question_id, repetition)
);
GO
