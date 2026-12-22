-- ai.data_freshness: latest data date per dataset, one row for each of the 13 dataset keys. Computed at query time.
-- Contract: FSD E06 section 6.1 (DATA-008): dataset, as_of_date (NULL = no rows), source (max_date | upload_log).
-- Sources:
--   activation    MAX([Activation Date])  dbo.TBL_ACTIVATION_DUMP     business date, not the upload time LMD
--   tertiary      MAX(INVOICEDATE2)       dbo.TBL_TERTIARY_DUMP       business date, not the upload time LMD
--   secondary     MAX(INVOICEDATE2)       dbo.TBL_SECONDARY_DUMP      empty today, so NULL
--   market_os     MAX(MS_DATE)            dbo.TBL_MARKET_OS
--   stock_dealer  date of MAX(LMD)        dbo.TBL_DEALER_STOCK_DUMP   snapshot without a business date: upload time
--   stock_mdd     date of MAX(LMD)        dbo.TBL_MDD_STOCK_DUMP      snapshot without a business date: upload time
--   target        date of MAX(LMD)        dbo.TBL_MDD_TARGET          entry time; MonthYear is text and can lie ahead
--   payout        date of MAX(LMD)        dbo.TBL_DEALER_PAYOUT_LAST6_MONTH  upload time; the months are relative to it
-- Assumptions:
--   * stock_spd, spd_os, investment, ledger and price_list have no ai view yet: as_of_date is NULL until the
--     view is added, and "source" is a placeholder.
--   * Dates are stored in Indian time.
CREATE OR ALTER VIEW ai.data_freshness
AS
SELECT
    ISNULL(CAST(d.dataset AS varchar(40)), '')   AS dataset,
    CAST(d.as_of_date AS date)                   AS as_of_date,
    ISNULL(CAST(d.source AS varchar(20)), '')    AS source
FROM (VALUES
    ('activation',   (SELECT MAX(a.[Activation Date]) FROM dbo.TBL_ACTIVATION_DUMP AS a),            'max_date'),
    ('tertiary',     (SELECT MAX(t.INVOICEDATE2) FROM dbo.TBL_TERTIARY_DUMP AS t),                   'max_date'),
    ('secondary',    (SELECT MAX(s.INVOICEDATE2) FROM dbo.TBL_SECONDARY_DUMP AS s),                  'max_date'),
    ('target',       (SELECT CAST(MAX(g.LMD) AS date) FROM dbo.TBL_MDD_TARGET AS g),                 'upload_log'),
    ('stock_spd',    NULL,                                                                           'upload_log'),
    ('stock_mdd',    (SELECT CAST(MAX(p.LMD) AS date) FROM dbo.TBL_MDD_STOCK_DUMP AS p),             'upload_log'),
    ('stock_dealer', (SELECT CAST(MAX(q.LMD) AS date) FROM dbo.TBL_DEALER_STOCK_DUMP AS q),          'upload_log'),
    ('market_os',    (SELECT MAX(o.MS_DATE) FROM dbo.TBL_MARKET_OS AS o),                            'max_date'),
    ('spd_os',       NULL,                                                                           'max_date'),
    ('investment',   NULL,                                                                           'max_date'),
    ('payout',       (SELECT CAST(MAX(y.LMD) AS date) FROM dbo.TBL_DEALER_PAYOUT_LAST6_MONTH AS y),   'upload_log'),
    ('ledger',       NULL,                                                                           'max_date'),
    ('price_list',   NULL,                                                                           'max_date')
) AS d (dataset, as_of_date, source);
GO
