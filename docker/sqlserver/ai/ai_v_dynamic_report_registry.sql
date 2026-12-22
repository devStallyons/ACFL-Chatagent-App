-- ai.v_dynamic_report_registry: the portal's list of dynamic reports (DTBL_* tables). Read by the catalogue harvest
-- (FSD E06 section 3.8) and required by the connection test (FSD E02 check 12). No rows is valid.
-- Source: dbo.TBL_DYNAMIC_REPORT
--   REPORT_TABLE_NAME, REPORT_NAME, REPORT_IN, SerialNo, HEX, AF, DF, LMD
-- Assumptions:
--   * All rows are returned with the raw flags af (probably "active") and df (probably "deleted"); the reader decides.
--   * Left out because they may hold personal data: LMU (user who changed the row) and REPORT_FOR (free text).
CREATE OR ALTER VIEW ai.v_dynamic_report_registry
AS
SELECT
    r.REPORT_TABLE_NAME   AS report_table_name,
    r.REPORT_NAME         AS report_name,
    r.REPORT_IN           AS report_in,
    r.SerialNo            AS serial_no,
    r.HEX                 AS hex,
    r.AF                  AS af,
    r.DF                  AS df,
    r.LMD                 AS lmd
FROM dbo.TBL_DYNAMIC_REPORT AS r;
GO
