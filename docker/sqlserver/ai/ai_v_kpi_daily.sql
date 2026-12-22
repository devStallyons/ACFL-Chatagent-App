-- ai.v_kpi_daily: activation, tertiary and secondary per day, dealer, MDD and model; one row per key.
-- Sources:
--   dbo.TBL_ACTIVATION_DUMP  [Activation Date], [Tertiary Buyer Code], [Tertiary Seller Code], [Product Code], Qty, VAL
--   dbo.TBL_TERTIARY_DUMP    INVOICEDATE2, Buyer2, Seller2, itemid2, Quantity, Net_Value
--   dbo.TBL_SECONDARY_DUMP   INVOICEDATE2, Buyer2, itemid2, Quantity (text), Net_Value
-- Assumptions, to confirm with the portal's view code:
--   * Activation: dealer = [Tertiary Buyer Code], MDD = [Tertiary Seller Code], model = [Product Code], date = [Activation Date].
--   * Tertiary: dealer = Buyer2, MDD = Seller2, model = itemid2, date = INVOICEDATE2.
--   * Secondary is billing into the MDD (DR-0218, option a, still open): MDD = Buyer2 and dealer_code is NULL, so a
--     dealer-scoped user sees no secondary rows. The table is empty today. If secondary means MDD to dealer,
--     use Buyer2 as dealer_code and Seller2 as mdd_code here.
--   * Every dump row counts: rows of one key are added, negative rows are returns or adjustments and are kept, and
--     no row is dropped by [Activation Type] or Transaction_Type. The double counting known from the DSR report
--     is in that report, not in the dumps. A file uploaded twice would count twice.
--   * A measure without rows for the key is 0, not NULL. ai.data_freshness tells whether a dataset is loaded at all.
--   * Secondary Quantity is text. Text that is not a number (also '1,234' and blank text) is ignored; if the key has
--     secondary rows and none is readable, secondary_qty is NULL, not 0, while secondary_value keeps its amount.
--     NULL in a numeric source column (Qty, VAL, Quantity of tertiary, Net_Value) adds nothing.
--   * Values are rupees as stored (float).
--   * A blank code means "no code" and is returned as NULL, as in ai.v_dealer_mapping.
CREATE OR ALTER VIEW ai.v_kpi_daily
AS
WITH movement AS
(
    SELECT
        a.[Activation Date]                                         AS kpi_date,
        CAST(NULLIF(a.[Tertiary Buyer Code], N'') AS nvarchar(64))  AS dealer_code,
        CAST(NULLIF(a.[Tertiary Seller Code], N'') AS nvarchar(64)) AS mdd_code,
        CAST(NULLIF(a.[Product Code], N'') AS nvarchar(64))         AS model_code,
        a.Qty                                                       AS activation_qty,
        a.VAL                                                       AS activation_value,
        CAST(0 AS float)                                            AS tertiary_qty,
        CAST(0 AS float)                                            AS tertiary_value,
        CAST(NULL AS float)                                         AS secondary_qty,
        CAST(0 AS float)                                            AS secondary_value,
        0                                                           AS is_secondary
    FROM dbo.TBL_ACTIVATION_DUMP AS a

    UNION ALL

    SELECT t.INVOICEDATE2, CAST(NULLIF(t.Buyer2, N'') AS nvarchar(64)), CAST(NULLIF(t.Seller2, N'') AS nvarchar(64)), CAST(NULLIF(t.itemid2, N'') AS nvarchar(64)),
           0, 0, t.Quantity, t.Net_Value, NULL, 0, 0
    FROM dbo.TBL_TERTIARY_DUMP AS t

    UNION ALL

    SELECT s.INVOICEDATE2, NULL, CAST(NULLIF(s.Buyer2, N'') AS nvarchar(64)), CAST(NULLIF(s.itemid2, N'') AS nvarchar(64)),
           -- NULLIF: SQL Server converts blank text to 0 for float.
           0, 0, 0, 0, TRY_CAST(NULLIF(s.Quantity, N'') AS float), s.Net_Value, 1
    FROM dbo.TBL_SECONDARY_DUMP AS s
)
SELECT
    m.kpi_date,
    m.dealer_code,
    m.mdd_code,
    m.model_code,
    ISNULL(SUM(m.activation_qty), 0)     AS activation_qty,
    ISNULL(SUM(m.activation_value), 0)   AS activation_value,
    ISNULL(SUM(m.tertiary_qty), 0)       AS tertiary_qty,
    ISNULL(SUM(m.tertiary_value), 0)     AS tertiary_value,
    CASE WHEN MAX(m.is_secondary) = 1 THEN SUM(m.secondary_qty) ELSE 0 END AS secondary_qty,
    ISNULL(SUM(m.secondary_value), 0)    AS secondary_value
FROM movement AS m
GROUP BY m.kpi_date, m.dealer_code, m.mdd_code, m.model_code;
GO
