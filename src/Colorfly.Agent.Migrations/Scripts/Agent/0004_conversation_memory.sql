-- Rolling summaries, last queries and stored results (E04 §6). Times are UTC.
-- Ids have the binary collation of the tables in 0003.
CREATE TABLE app.conversation_summary
(
    thread_id        nvarchar(64)  COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT FK_conversation_summary_thread REFERENCES app.thread (thread_id),
    version          int           NOT NULL,
    tenant_id        uniqueidentifier NOT NULL,
    user_id          nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
    summary_text     nvarchar(max) NOT NULL,
    covers_until_seq int           NOT NULL,
    prompt_version   varchar(32)   NOT NULL,
    input_tokens     int           NOT NULL,
    output_tokens    int           NOT NULL,
    created_at       datetime2(3)  NOT NULL,
    CONSTRAINT PK_conversation_summary PRIMARY KEY (thread_id, version)
);
GO

CREATE TABLE app.last_query_spec
(
    thread_id  nvarchar(64)  COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT FK_last_query_spec_thread REFERENCES app.thread (thread_id),
    version    int           NOT NULL,
    tenant_id  uniqueidentifier NOT NULL,
    user_id    nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
    run_id     nvarchar(64)  COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT FK_last_query_spec_run REFERENCES app.run (run_id),
    tier       tinyint       NOT NULL CONSTRAINT CK_last_query_spec_tier CHECK (tier IN (1, 2, 3)),
    spec_json  nvarchar(max) NOT NULL CONSTRAINT CK_last_query_spec_spec CHECK (ISJSON(spec_json) = 1),
    patch_json nvarchar(max) NULL CONSTRAINT CK_last_query_spec_patch CHECK (ISJSON(patch_json) = 1),
    diff_json  nvarchar(max) NULL CONSTRAINT CK_last_query_spec_diff CHECK (ISJSON(diff_json) = 1),
    created_at datetime2(3)  NOT NULL,
    CONSTRAINT PK_last_query_spec PRIMARY KEY (thread_id, version)
);
GO

-- byte_size and sha256 are those of the compressed chunks in their order, before
-- the encryption. chunk_rows: rows in every chunk but the last one.
CREATE TABLE app.result_set
(
    handle          varchar(30)   COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT PK_result_set PRIMARY KEY,
    tenant_id       uniqueidentifier NOT NULL,
    user_id         nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
    thread_id       nvarchar(64)  COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT FK_result_set_thread REFERENCES app.thread (thread_id),
    run_id          nvarchar(64)  COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT FK_result_set_run REFERENCES app.run (run_id),
    columns_json    nvarchar(max) NOT NULL CONSTRAINT CK_result_set_columns CHECK (ISJSON(columns_json) = 1),
    row_count       int           NOT NULL,
    truncated       bit           NOT NULL,
    cap             int           NOT NULL,
    chunk_count     int           NOT NULL,
    chunk_rows      int           NOT NULL,
    byte_size       bigint        NOT NULL,
    sha256          binary(32)    NOT NULL,
    aggregates_json nvarchar(max) NOT NULL CONSTRAINT CK_result_set_aggregates CHECK (ISJSON(aggregates_json) = 1),
    created_at      datetime2(3)  NOT NULL,
    expires_at      datetime2(3)  NOT NULL
);

-- For the purge (FR-CONV-009, MVP).
CREATE INDEX IX_result_set_expires ON app.result_set (expires_at);
GO

-- rows_gzip: gzip of a JSON array of rows, encrypted with the key ring under the
-- purpose colorfly.results.<tenant_id> (DR-0106).
CREATE TABLE app.result_chunk
(
    handle    varchar(30)      COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT FK_result_chunk_set REFERENCES app.result_set (handle),
    chunk_no  int              NOT NULL,
    tenant_id uniqueidentifier NOT NULL,
    rows_gzip varbinary(max)   NOT NULL,
    CONSTRAINT PK_result_chunk PRIMARY KEY (handle, chunk_no)
);
GO
