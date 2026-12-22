-- ai.v_stock_mdd: MDD (distributor) stock per snapshot date, MDD and model; one row per key.
-- Sources: dbo.TBL_MDD_STOCK_DUMP (partnercode, ProductCode, Qty, LMD) and ai.v_dim_model (dp).
-- Needs ai.v_dim_model first.
-- Assumptions:
--   * partnercode is the MDD or SMD account code; snapshot_date = date of LMD (upload time), the dump has no business date.
--   * Rows of one MDD and model on the same date are added.
--   * stock_value = stock_qty x DP of ai.v_dim_model (one row per SKU, no fan-out); NULL without a master row or DP.
--   * The rows are grouped by the codes before they are cut to nvarchar(64). SQL Server cannot estimate a group by
--     cut codes: it then expects one row and joins every stock row on its own (over 60 s instead of 0.2 s on a real
--     distributor database, 2026-12-15). Codes longer than 64 characters, which the contract does not allow, could
--     therefore give two rows with the same key.
--   * A blank code means "no code" and is returned as NULL, as in ai.v_dealer_mapping.
CREATE OR ALTER VIEW ai.v_stock_mdd
AS
WITH stock AS
(
    SELECT
        CAST(s.LMD AS date)                                AS snapshot_date,
        CAST(NULLIF(s.partnercode, N'') AS nvarchar(64))   AS mdd_code,
        CAST(NULLIF(s.ProductCode, N'') AS nvarchar(64))   AS model_code,
        SUM(CAST(s.Qty AS bigint))                         AS stock_qty
    FROM dbo.TBL_MDD_STOCK_DUMP AS s
    GROUP BY CAST(s.LMD AS date), NULLIF(s.partnercode, N''), NULLIF(s.ProductCode, N'')
)
SELECT
    s.snapshot_date,
    s.mdd_code,
    s.model_code,
    s.stock_qty,
    s.stock_qty * m.dp AS stock_value
FROM stock AS s
LEFT JOIN ai.v_dim_model AS m ON m.model_code = s.model_code;
GO
