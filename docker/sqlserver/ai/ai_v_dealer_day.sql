-- ai.v_dealer_day: one row per mapped dealer and calendar day, with whether the dealer had an activation that day.
-- It lets the catalogue count dealers in a period: all mapped dealers, those that sold and those that did not.
-- Sources:
--   ai.v_dealer_mapping  dealer_code (unique): the dealers there are
--   ai.v_kpi_daily       kpi_date, dealer_code, activation_qty: the days a dealer sold
-- Assumptions, to confirm:
--   * TBL_DEALER_MAPPING has no date, so every day uses today's mapping: a dealer mapped this month counts in
--     earlier months too, and a dealer removed from the mapping is missing from them.
--   * The days run from 1 April 2015 to today in Indian time (UTC + 5:30). A question about a later day finds no rows.
--   * A dealer sold on a day if one row of ai.v_kpi_daily for that day (one MDD and model) has more than 0 activations,
--     as in the metric wod_sell_out. Dealers that sold but are not in the mapping are not here.
--   * The day numbers are made from digits, so the view needs no calendar table and runs on any SQL Server version.
--     A question reads only the days of its period: about 2,000 dealers make 31 x 2,000 rows for a month.
CREATE OR ALTER VIEW ai.v_dealer_day
AS
WITH digit AS
(
    SELECT n FROM (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS d (n)
),
calendar AS
(
    SELECT DATEADD(day, a.n + 10 * b.n + 100 * c.n + 1000 * e.n, CAST('2015-04-01' AS date)) AS day_date
    FROM digit AS a CROSS JOIN digit AS b CROSS JOIN digit AS c CROSS JOIN digit AS e
),
selling AS
(
    SELECT DISTINCT k.kpi_date, k.dealer_code
    FROM ai.v_kpi_daily AS k
    WHERE k.activation_qty > 0 AND k.dealer_code IS NOT NULL
)
SELECT
    c.day_date                                               AS day_date,
    m.dealer_code                                            AS dealer_code,
    CAST(CASE WHEN s.dealer_code IS NULL THEN 0 ELSE 1 END AS int) AS has_activation
FROM calendar AS c
CROSS JOIN ai.v_dealer_mapping AS m
LEFT JOIN selling AS s ON s.kpi_date = c.day_date AND s.dealer_code = m.dealer_code
WHERE c.day_date <= CAST(DATEADD(minute, 330, SYSUTCDATETIME()) AS date);
GO
