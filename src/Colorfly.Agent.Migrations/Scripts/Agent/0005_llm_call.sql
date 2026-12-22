-- One row per model call (E05 §6): tokens and times, never a text. Times are UTC.
-- The token columns hold what the provider had reported when the call ended, and
-- are null when that was nothing. input_tokens does not contain the cached ones.
CREATE TABLE app.llm_call
(
    llm_call_id        uniqueidentifier NOT NULL CONSTRAINT PK_llm_call PRIMARY KEY,
    run_id             nvarchar(64)  COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT FK_llm_call_run REFERENCES app.run (run_id),
    tenant_id          uniqueidentifier NOT NULL,
    seq                tinyint       NOT NULL,
    purpose            varchar(20)   NOT NULL CONSTRAINT CK_llm_call_purpose CHECK (purpose IN ('loop', 'regenerate', 'summary')),
    route              varchar(12)   NOT NULL CONSTRAINT CK_llm_call_route CHECK (route IN ('claude_api', 'bedrock')),
    model_wire_id      varchar(64)   NOT NULL,
    model_canonical_id varchar(32)   NOT NULL CONSTRAINT CK_llm_call_model CHECK (model_canonical_id = 'claude-opus-5-5'),
    effort             varchar(8)    NOT NULL,
    prefix_hash        char(64)      NOT NULL,
    input_tokens       int           NULL,
    cache_read_tokens  int           NULL,
    cache_write_tokens int           NULL,
    output_tokens      int           NULL,
    stop_reason        varchar(20)   NULL,
    attempts           tinyint       NOT NULL,
    error_type         varchar(40)   NULL,
    latency_ms         int           NOT NULL,
    first_event_ms     int           NULL,
    started_at         datetime2(3)  NOT NULL
);

CREATE INDEX IX_llm_call_run ON app.llm_call (run_id);

-- For the monthly usage of a tenant (E13).
CREATE INDEX IX_llm_call_tenant ON app.llm_call (tenant_id, started_at);
GO
