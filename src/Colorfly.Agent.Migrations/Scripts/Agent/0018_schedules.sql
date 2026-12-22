-- Schedules of reports (E11 section 6). Times are UTC; the recurrence is an RRULE in the time zone of the row. A
-- schedule names its recipient only by the id of a verified contact (BR-SCH-E11-16), never by an address.

CREATE TABLE app.schedule
(
    schedule_id          uniqueidentifier NOT NULL CONSTRAINT PK_schedule PRIMARY KEY,
    tenant_id            uniqueidentifier NOT NULL,
    user_id              nvarchar(128)  COLLATE Latin1_General_100_BIN2 NOT NULL,
    role                 varchar(16)    NOT NULL,
    thread_id            nvarchar(64)   COLLATE Latin1_General_100_BIN2 NULL,
    run_id               nvarchar(64)   COLLATE Latin1_General_100_BIN2 NULL,
    title                nvarchar(200)  NOT NULL,
    interpretation       nvarchar(500)  NULL,
    spec_json            nvarchar(max)  NOT NULL CONSTRAINT CK_schedule_spec CHECK (ISJSON(spec_json) = 1),
    tier                 tinyint        NOT NULL CONSTRAINT CK_schedule_tier CHECK (tier IN (1, 2, 3)),
    rrule                varchar(256)   NOT NULL,
    tz                   varchar(64)    NOT NULL CONSTRAINT DF_schedule_tz DEFAULT 'Asia/Kolkata',
    dtstart_local        datetime2(0)   NOT NULL,
    channel              varchar(10)    NOT NULL CONSTRAINT CK_schedule_channel CHECK (channel IN ('email', 'whatsapp')),
    format               varchar(8)     NOT NULL CONSTRAINT CK_schedule_format CHECK (format IN ('xlsx', 'csv', 'docx', 'pdf')),
    language             varchar(8)     NOT NULL,
    recipient_ref        uniqueidentifier NOT NULL,
    recipient_masked     nvarchar(64)   NOT NULL,
    status               varchar(10)    NOT NULL CONSTRAINT CK_schedule_status CHECK (status IN ('Draft', 'Active', 'Paused', 'Stopped', 'Failed')),
    pause_reason         varchar(32)    NULL,
    stop_reason          varchar(32)    NULL,
    confirmation_id      varchar(30)    COLLATE Latin1_General_100_BIN2 NULL,
    next_run_at          datetime2(3)   NULL,
    last_run_at          datetime2(3)   NULL,
    consecutive_failures int            NOT NULL CONSTRAINT DF_schedule_failures DEFAULT 0,
    created_at           datetime2(3)   NOT NULL,
    confirmed_at         datetime2(3)   NULL,
    stopped_at           datetime2(3)   NULL,
    updated_at           datetime2(3)   NOT NULL,
    row_version          rowversion     NOT NULL
);

-- The dispatcher looks for due Active schedules; lists and limits go by owner.
CREATE INDEX IX_schedule_due ON app.schedule (status, next_run_at);
CREATE INDEX IX_schedule_owner ON app.schedule (tenant_id, user_id, status);
CREATE INDEX IX_schedule_contact ON app.schedule (recipient_ref) INCLUDE (status, channel);
GO

-- One row per occurrence (BR-SCH-E11-10): the unique key makes a second claim of the same occurrence fail.
CREATE TABLE app.schedule_run
(
    schedule_run_id uniqueidentifier NOT NULL CONSTRAINT PK_schedule_run PRIMARY KEY,
    schedule_id     uniqueidentifier NOT NULL CONSTRAINT FK_schedule_run_schedule REFERENCES app.schedule (schedule_id),
    tenant_id       uniqueidentifier NOT NULL,
    planned_at      datetime2(3)     NOT NULL,
    queued_at       datetime2(3)     NULL,
    started_at      datetime2(3)     NULL,
    finished_at     datetime2(3)     NULL,
    outcome         varchar(16)      NOT NULL CONSTRAINT CK_schedule_run_outcome
        CHECK (outcome IN ('Planned', 'Running', 'Retrying', 'Delivered', 'NoData', 'Skipped', 'Failed', 'Missed', 'Cancelled')),
    reason_code     varchar(40)      NULL,
    retry_count     tinyint          NOT NULL CONSTRAINT DF_schedule_run_retries DEFAULT 0,
    next_attempt_at datetime2(3)     NULL,
    row_count       int              NULL,
    truncated       bit              NOT NULL CONSTRAINT DF_schedule_run_truncated DEFAULT 0,
    file_id         varchar(30)      COLLATE Latin1_General_100_BIN2 NULL,
    delivery_id     uniqueidentifier NULL,
    run_id          nvarchar(64)     COLLATE Latin1_General_100_BIN2 NULL,
    CONSTRAINT UQ_schedule_run_occurrence UNIQUE (schedule_id, planned_at)
);

-- Runs waiting for a worker or for their next attempt.
CREATE INDEX IX_schedule_run_open ON app.schedule_run (outcome, next_attempt_at) WHERE outcome IN ('Planned', 'Retrying', 'Running');
GO
