-- ai.v_dealer_payout: what a dealer earned per payout type and month. No dealer name.
-- Source: dbo.TBL_DEALER_PAYOUT_LAST6_MONTH  PayoutType, DealerCode, M, M1, M2, M3, M4, M5, M6, LMD (DealerName left out)
-- Assumptions, to confirm with the portal:
--   * The table holds one row per dealer and payout type, with the amounts of seven months side by side: M is the month
--     of the upload (LMD), M1 the month before, and so on up to M6.
--   * When rows of several uploads are in the table, the newest upload of a dealer, type and month counts, so a month is
--     never added twice.
--   * NULL means "no payout for that month" and gives no row; 0 is kept.
--   * month_year is text like '2026-12', as in ai.v_target_mdd. Amounts are rupees as stored (float).
--   * A blank code means "no code" and is returned as NULL, as in ai.v_dealer_mapping.
CREATE OR ALTER VIEW ai.v_dealer_payout
AS
WITH amounts AS
(
    SELECT
        CAST(CONVERT(char(7), DATEADD(month, -a.months_back, CAST(p.LMD AS date)), 126) AS nvarchar(7)) AS month_year,
        CAST(NULLIF(p.DealerCode, N'') AS nvarchar(64))   AS dealer_code,
        CAST(NULLIF(p.PayoutType, N'') AS nvarchar(100))  AS payout_type,
        a.amount                                          AS payout_amount,
        ROW_NUMBER() OVER (
            PARTITION BY p.DealerCode, p.PayoutType, CONVERT(char(7), DATEADD(month, -a.months_back, CAST(p.LMD AS date)), 126)
            ORDER BY p.LMD DESC)                          AS newest
    FROM dbo.TBL_DEALER_PAYOUT_LAST6_MONTH AS p
    CROSS APPLY (VALUES (0, p.M), (1, p.M1), (2, p.M2), (3, p.M3), (4, p.M4), (5, p.M5), (6, p.M6)) AS a (months_back, amount)
    WHERE a.amount IS NOT NULL AND p.LMD IS NOT NULL
)
SELECT month_year, dealer_code, payout_type, payout_amount
FROM amounts
WHERE newest = 1;
GO
