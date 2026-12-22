-- The retention purge (E04 UC-CONV-06, FR-CONV-009, DR-0076) and the erasure of a user (E15 UC-SEC-11,
-- NFR-PRIV-004). Times are UTC.
--
-- A purged thread keeps its row and the rows of its runs: model calls, queries, feedback and the usage of the
-- day refer to the runs, and E13 keeps them (E04 section 3.6 step 3). The thread row loses its title, and
-- purged_at says that its content is gone (E04 section 8.1: Active or Deleted -> Purged).
ALTER TABLE app.thread ADD purged_at datetime2(3) NULL;
GO

-- The threads due for the purge: deleted by their user, or without activity for a year.
CREATE INDEX IX_thread_purge_deleted ON app.thread (deleted_at) WHERE purged_at IS NULL AND deleted_at IS NOT NULL;
CREATE INDEX IX_thread_purge_activity ON app.thread (last_activity_at) WHERE purged_at IS NULL;

-- The runs of a user, for the erasure.
CREATE INDEX IX_run_owner ON app.run (tenant_id, user_id);
GO

-- Users whose data was erased (BR-SEC-E15-14). Only the keyed pseudonym is kept, never the user code. The audit
-- tables are append-only ledger tables that no login can change (BR-AUD-E13-05), so their user ids stay as they
-- were written; the audit readers show the pseudonym for every row of an erased user from before erased_at.
CREATE TABLE app.erased_user
(
    tenant_id uniqueidentifier NOT NULL,
    pseudonym varchar(32)      COLLATE Latin1_General_100_BIN2 NOT NULL,
    erased_at datetime2(3)     NOT NULL,
    ticket    nvarchar(100)    NOT NULL,
    erased_by nvarchar(128)    NOT NULL,
    CONSTRAINT PK_erased_user PRIMARY KEY (tenant_id, pseudonym)
);
GO
