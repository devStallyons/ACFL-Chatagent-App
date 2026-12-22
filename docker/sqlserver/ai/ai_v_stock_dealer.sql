-- ai.v_stock_dealer: dealer stock per snapshot date, dealer and model; one row per key.
-- Sources: dbo.TBL_DEALER_STOCK_DUMP (DealerCode, ProductCode, AvblStock, LMD) and ai.v_dim_model (dp).
-- Needs ai.v_dim_model first.
-- Assumptions:
--   * snapshot_date = date of LMD (upload time); the upload carries no reliable business date for the stock itself.
--     The portal appears to replace the previous snapshot. If several dates are kept, always filter on one snapshot_date.
--   * Rows of one dealer and model on the same date (for example two sellers) are added.
--   * The dump can have one row per device, with its IMEI or serial number in AvblStock: 11 or more characters
--     count as one unit.
--   * Otherwise AvblStock is a quantity as text. Text that is not a number (also '1,234') is ignored; if no row of the key is readable,
--     stock_qty is NULL, not 0. Negative stock is kept.
--   * stock_value = stock_qty x DP of ai.v_dim_model, which has one row per SKU, so a duplicate SKU in
--     TBL_SKU_MAS cannot multiply stock. NULL when the model has no master row or no DP.
--   * The rows are grouped by the codes before they are cut to nvarchar(64). SQL Server cannot estimate a group by
--     cut codes: it then expects one row and joins every stock row on its own (over 60 s instead of 0.2 s on a real
--     distributor database, 2026-12-15). Codes longer than 64 characters, which the contract does not allow, could
--     therefore give two rows with the same key.
--   * A blank code means "no code" and is returned as NULL, as in ai.v_dealer_mapping.
CREATE OR ALTER VIEW ai.v_stock_dealer
AS
WITH stock AS
(
    SELECT
        CAST(s.LMD AS date)                                AS snapshot_date,
        CAST(NULLIF(s.DealerCode, N'') AS nvarchar(64))    AS dealer_code,
        CAST(NULLIF(s.ProductCode, N'') AS nvarchar(64))   AS model_code,
        SUM(CASE WHEN LEN(s.AvblStock) >= 11 THEN 1 ELSE TRY_CAST(s.AvblStock AS decimal(18, 2)) END) AS stock_qty
    FROM dbo.TBL_DEALER_STOCK_DUMP AS s
    GROUP BY CAST(s.LMD AS date), NULLIF(s.DealerCode, N''), NULLIF(s.ProductCode, N'')
)
SELECT
    s.snapshot_date,
    s.dealer_code,
    s.model_code,
    s.stock_qty,
    s.stock_qty * m.dp AS stock_value
FROM stock AS s
LEFT JOIN ai.v_dim_model AS m ON m.model_code = s.model_code;
GO
