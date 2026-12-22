-- ai.v_market_os: market outstanding per punched entry. No outlet name, no user who punched it, no IP address.
-- Source: dbo.TBL_MARKET_OS
--   MS_DATE, DMS_CODE, MARKET_OS, [0-15 Days], [16-25 Days], [> 25 Days]
-- Assumptions:
--   * DMS_CODE is the dealer code; MS_DATE is the business date; amounts are rupees.
--   * One row per entry: a dealer can have several dates (and, if punched twice, several rows for one date).
--   * The flags AF and DF (probably "active" and "deleted") are not applied: their meaning is not documented.
--     Please confirm whether rows with DF = 1 or AF = 0 must be left out.
--   * A blank code means "no code" and is returned as NULL, as in ai.v_dealer_mapping.
CREATE OR ALTER VIEW ai.v_market_os
AS
SELECT
    o.MS_DATE                                       AS os_date,
    CAST(NULLIF(o.DMS_CODE, N'') AS nvarchar(64))   AS dealer_code,
    o.MARKET_OS                                     AS market_os,
    o.[0-15 Days]                                   AS os_0_15_days,
    o.[16-25 Days]                                  AS os_16_25_days,
    o.[> 25 Days]                                   AS os_over_25_days
FROM dbo.TBL_MARKET_OS AS o;
GO
