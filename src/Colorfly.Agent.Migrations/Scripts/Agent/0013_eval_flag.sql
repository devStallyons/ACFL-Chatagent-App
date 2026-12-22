-- Runs of an evaluation (E14, BR-ADM-E14-13). They go through the same pipeline as the
-- questions of users, so they must be told apart everywhere: they do not count for the
-- budget of the tenant, and their cost is summed on its own.
ALTER TABLE app.run ADD is_eval bit NOT NULL CONSTRAINT DF_run_is_eval DEFAULT 0;
GO

CREATE INDEX IX_run_tenant ON app.run (tenant_id, started_at) INCLUDE (status, is_eval) WITH (DROP_EXISTING = ON);
GO

-- Null in the records from before this column: no run was one of an evaluation then. A
-- ledger table takes no new column that is NOT NULL.
ALTER TABLE audit.audit_run ADD is_eval bit NULL;
GO

-- The other columns are without evaluation.
ALTER TABLE app.usage_daily ADD
    eval_runs      int            NOT NULL CONSTRAINT DF_usage_daily_eval_runs DEFAULT 0,
    eval_llm_calls int            NOT NULL CONSTRAINT DF_usage_daily_eval_calls DEFAULT 0,
    eval_cost_usd  decimal(14, 6) NOT NULL CONSTRAINT DF_usage_daily_eval_cost DEFAULT 0;
GO
