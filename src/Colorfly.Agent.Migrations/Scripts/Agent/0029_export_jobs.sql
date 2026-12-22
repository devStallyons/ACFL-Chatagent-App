-- The background export of more than 5,000 rows (E09 UC-EXP-02, FR-EXP-007). The job RenderExport(fileId) works on
-- the file row of 0009, which already has the status Pending and job_id. What the job needs besides the row, and what
-- the run that waits for it and an explicit cancel note, is kept here. app.[file] is a tenant table of the policy of
-- 0026 already. Times are UTC.
--
--   job_role, job_client      the portal role and the client of the request: the job resolves the row scope of
--                             the user again with this role (BR-EXP-E09-48)
--   job_include_chart         create_export includeChart (docx and pdf)
--   job_mask_pii              personal data masked whatever the role may see
--   job_today                 the day of the request, for the periods of the query
--   job_attempts              renders begun; one automatic retry (UC-EXP-02 E1)
--   job_heartbeat_at          a render that runs; a stale one holds no place of the tenant
--   job_wait_until            a run that is still connected waits for the file until then
--   job_handover              who gave the result to the user: 'run' (the stream) or 'thread' (a part of the thread)
--   job_cancel_requested_at   POST /v1/agent/runs/{runId}/cancel (UC-EXP-02 5b)
ALTER TABLE app.[file] ADD
    job_role                nvarchar(16)  NULL,
    job_client              nvarchar(32)  NULL,
    job_include_chart       bit           NULL,
    job_mask_pii            bit           NULL,
    job_today               date          NULL,
    job_attempts            tinyint       NOT NULL CONSTRAINT DF_file_job_attempts DEFAULT 0,
    job_heartbeat_at        datetime2(3)  NULL,
    job_wait_until          datetime2(3)  NULL,
    job_handover            varchar(8)    NULL CONSTRAINT CK_file_job_handover CHECK (job_handover IN ('run', 'thread')),
    job_cancel_requested_at datetime2(3)  NULL;
GO

-- The renders of a tenant that run now (at most 2, BR-EXP-E09-16), and the background files of a run for a cancel.
CREATE INDEX IX_file_jobs ON app.[file] (tenant_id, status) INCLUDE (job_heartbeat_at) WHERE job_role IS NOT NULL;
CREATE INDEX IX_file_run ON app.[file] (run_id) WHERE job_role IS NOT NULL;
GO
