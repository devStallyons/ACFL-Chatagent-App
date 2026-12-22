-- The ai views of docker/sqlserver/ai (the DBA deliverable) in both fake tenants (dev and CI only; idempotent:
-- every script is CREATE OR ALTER). The folder is mounted at /ai in the sqlinit container. Runs after
-- 02_fake_tenants.sql (dbo tables, schema ai, role ai_reader). Same order as in ai/README.md.
:on error exit
SET NOCOUNT ON;
GO

-- ---------------------------------------------------------------- tenant A
USE colorfly_fake_a;
GO
:r /ai/ai_v_dealer_mapping.sql
:r /ai/ai_v_dim_model.sql
:r /ai/ai_v_kpi_daily.sql
:r /ai/ai_v_stock_dealer.sql
:r /ai/ai_v_stock_mdd.sql
:r /ai/ai_v_target_mdd.sql
:r /ai/ai_v_market_os.sql
:r /ai/ai_v_dealer_day.sql
:r /ai/ai_v_dealer_payout.sql
:r /ai/ai_user_scope.sql
:r /ai/ai_data_freshness.sql
:r /ai/ai_v_dynamic_report_registry.sql
:r /ai/ai_v_dynamic_report_columns.sql

-- ---------------------------------------------------------------- tenant B
USE colorfly_fake_b;
GO
:r /ai/ai_v_dealer_mapping.sql
:r /ai/ai_v_dim_model.sql
:r /ai/ai_v_kpi_daily.sql
:r /ai/ai_v_stock_dealer.sql
:r /ai/ai_v_stock_mdd.sql
:r /ai/ai_v_target_mdd.sql
:r /ai/ai_v_market_os.sql
:r /ai/ai_v_dealer_day.sql
:r /ai/ai_v_dealer_payout.sql
:r /ai/ai_user_scope.sql
:r /ai/ai_data_freshness.sql
:r /ai/ai_v_dynamic_report_registry.sql
:r /ai/ai_v_dynamic_report_columns.sql

USE master;
GO

PRINT 'colorfly_fake_a, colorfly_fake_b: ai views ready';
GO
