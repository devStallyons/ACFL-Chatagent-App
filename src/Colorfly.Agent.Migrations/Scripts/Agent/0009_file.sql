-- Files a user can download (E09 section 6). Times are UTC. The bytes are on the files volume under storage_ref,
-- a relative path that starts with the tenant id. name is ASCII (FR-EXP-010).
-- "Pending" and job_id are for the background export; link_revoked_at for signed links (MVP).
CREATE TABLE app.[file]
(
    file_id         varchar(30)   COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT PK_file PRIMARY KEY,
    tenant_id       uniqueidentifier NOT NULL,
    user_id         nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
    run_id          nvarchar(64)  COLLATE Latin1_General_100_BIN2 NULL CONSTRAINT FK_file_run REFERENCES app.run (run_id),
    schedule_run_id uniqueidentifier NULL,
    result_handle   varchar(30)   COLLATE Latin1_General_100_BIN2 NULL,
    format          varchar(8)    NOT NULL CONSTRAINT CK_file_format CHECK (format IN ('xlsx', 'csv', 'docx', 'pdf', 'png')),
    name            varchar(100)  NOT NULL,
    mime            varchar(100)  NOT NULL,
    size_bytes      bigint        NULL,
    sha256          binary(32)    NULL,
    storage_ref     varchar(200)  COLLATE Latin1_General_100_BIN2 NOT NULL,
    row_count       int           NULL,
    truncated       bit           NULL,
    tier            tinyint       NULL CONSTRAINT CK_file_tier CHECK (tier IN (1, 2, 3)),
    contains_pii    bit           NOT NULL,
    language        varchar(8)    NOT NULL,
    status          varchar(12)   NOT NULL CONSTRAINT CK_file_status CHECK (status IN ('Pending', 'Rendering', 'Ready', 'Failed', 'Expired', 'Deleted')),
    error_code      varchar(40)   NULL,
    job_id          nvarchar(64)  NULL,
    download_count  int           NOT NULL CONSTRAINT DF_file_download_count DEFAULT 0,
    link_revoked_at datetime2(3)  NULL,
    created_at      datetime2(3)  NOT NULL,
    expires_at      datetime2(3)  NOT NULL,
    deleted_at      datetime2(3)  NULL
);

-- For the hourly limit of a user, and for the purge.
CREATE INDEX IX_file_user ON app.[file] (tenant_id, user_id, created_at);
CREATE INDEX IX_file_status ON app.[file] (status, expires_at);
GO

-- What the rows alone do not say: query, labels, units and the reasons of empty cells. Null for older results.
ALTER TABLE app.result_set ADD answer_json nvarchar(max) NULL CONSTRAINT CK_result_set_answer CHECK (ISJSON(answer_json) = 1);
GO
