-- Threads, runs and messages of the chat API (E03 §6, E04 §6). Times are UTC.
-- The other tables of E04 (summaries, last-query specs, results) come with E04.
--
-- Ids and user codes have a binary collation: they are compared with case
-- (BR-API-E03-04), so asm-t01 can never reach a thread of ASM-T01.
CREATE TABLE app.thread
(
    thread_id        nvarchar(64)  COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT PK_thread PRIMARY KEY,
    tenant_id        uniqueidentifier NOT NULL,
    user_id          nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
    title            nvarchar(60)  NOT NULL,
    created_at       datetime2(3)  NOT NULL,
    last_activity_at datetime2(3)  NOT NULL,
    deleted_at       datetime2(3)  NULL,
    summary_due      bit           NOT NULL CONSTRAINT DF_thread_summary_due DEFAULT 0
);

CREATE INDEX IX_thread_owner ON app.thread (tenant_id, user_id, last_activity_at DESC) WHERE deleted_at IS NULL;
GO

CREATE TABLE app.run
(
    run_id              nvarchar(64)  COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT PK_run PRIMARY KEY,
    thread_id           nvarchar(64)  COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT FK_run_thread REFERENCES app.thread (thread_id),
    tenant_id           uniqueidentifier NOT NULL,
    user_id             nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
    role                varchar(16)   NOT NULL,
    client              varchar(48)   NOT NULL,
    input_mode          varchar(8)    NOT NULL CONSTRAINT CK_run_input_mode CHECK (input_mode IN ('text', 'voice')),
    status              varchar(12)   NOT NULL CONSTRAINT CK_run_status CHECK (status IN ('Running', 'Finished', 'Error', 'Cancelled')),
    tier                tinyint       NULL,
    outcome             varchar(16)   NULL,
    error_code          varchar(40)   NULL,
    started_at          datetime2(3)  NOT NULL,
    ended_at            datetime2(3)  NULL,
    cancel_requested_at datetime2(3)  NULL,
    instance_id         varchar(64)   NOT NULL
);

-- One active run per thread (BR-API-E03-09).
CREATE UNIQUE INDEX UX_run_active ON app.run (thread_id) WHERE status = 'Running';

-- For the search for cancel requests twice a second, and for the orphan sweep.
CREATE INDEX IX_run_running ON app.run (instance_id) INCLUDE (cancel_requested_at, started_at, tenant_id, user_id) WHERE status = 'Running';

CREATE INDEX IX_run_thread ON app.run (thread_id);
GO

CREATE TABLE app.message
(
    message_id        varchar(30)   NOT NULL CONSTRAINT PK_message PRIMARY KEY,
    client_message_id nvarchar(64)  NULL,
    thread_id         nvarchar(64)  COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT FK_message_thread REFERENCES app.thread (thread_id),
    run_id            nvarchar(64)  COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT FK_message_run REFERENCES app.run (run_id),
    tenant_id         uniqueidentifier NOT NULL,
    user_id           nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
    role              varchar(10)   NOT NULL CONSTRAINT CK_message_role CHECK (role IN ('user', 'assistant')),
    seq               int           NOT NULL,
    status            varchar(10)   NOT NULL CONSTRAINT CK_message_status CHECK (status IN ('complete', 'cancelled', 'error')),
    input_tokens      int           NULL,
    output_tokens     int           NULL,
    created_at        datetime2(3)  NOT NULL,
    CONSTRAINT UQ_message_seq UNIQUE (thread_id, seq)
);

CREATE INDEX IX_message_run ON app.message (run_id);
GO

CREATE TABLE app.message_part
(
    part_id      bigint IDENTITY NOT NULL CONSTRAINT PK_message_part PRIMARY KEY,
    message_id   varchar(30)     NOT NULL CONSTRAINT FK_message_part_message REFERENCES app.message (message_id),
    tenant_id    uniqueidentifier NOT NULL,
    part_no      smallint        NOT NULL,
    part_type    varchar(12)     NOT NULL CONSTRAINT CK_message_part_type CHECK (part_type IN ('text', 'tool_call', 'tool_result', 'custom')),
    name         nvarchar(64)    NULL,
    llm_text     nvarchar(max)   NULL,
    display_text nvarchar(max)   NULL,
    content_json nvarchar(max)   NULL CONSTRAINT CK_message_part_json CHECK (ISJSON(content_json) = 1),
    CONSTRAINT UQ_message_part_no UNIQUE (message_id, part_no)
);
GO

-- Sign of life of every instance: without it, the sweep could not tell a run
-- whose process died from a run that takes long (DR-0161).
CREATE TABLE app.agent_instance
(
    instance_id varchar(64)  NOT NULL CONSTRAINT PK_agent_instance PRIMARY KEY,
    last_seen   datetime2(3) NOT NULL
);
GO
