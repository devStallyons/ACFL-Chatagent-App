-- ai.v_dealer_mapping: one row per mapped dealer with its hierarchy codes. Codes only, no names or coordinates.
-- Source: dbo.TBL_DEALER_MAPPING (primary key Dealer_Code, so dealer_code is unique)
--   Dealer_Code, Dealer_Category, MDD_Code, Beat_Code, TSE_Code, SMD_Code, SO_Code, ASM_Code, ZM_CODE,
--   ACC_ASM_Code, ACC_ZM_CODE, SH_CODE, BM_CODE, ABM_Code, ZSM_Code
-- Assumptions:
--   * A blank code means "no code" and is returned as NULL, so reports show one "UnMapped" group.
--   * Codes fit nvarchar(64) (the length of the ai.user_scope contract).
--   * Dealers without a mapping row (UnMapped) are not listed; join to this view with LEFT JOIN.
CREATE OR ALTER VIEW ai.v_dealer_mapping
AS
SELECT
    CAST(m.Dealer_Code AS nvarchar(64))                      AS dealer_code,
    CAST(NULLIF(m.Dealer_Category, N'') AS nvarchar(100))    AS dealer_category,
    CAST(NULLIF(m.MDD_Code, N'') AS nvarchar(64))            AS mdd_code,
    CAST(NULLIF(m.Beat_Code, N'') AS nvarchar(64))           AS beat_code,
    CAST(NULLIF(m.TSE_Code, N'') AS nvarchar(64))            AS tse_code,
    CAST(NULLIF(m.SMD_Code, N'') AS nvarchar(64))            AS smd_code,
    CAST(NULLIF(m.SO_Code, N'') AS nvarchar(64))             AS so_code,
    CAST(NULLIF(m.ASM_Code, N'') AS nvarchar(64))            AS asm_code,
    CAST(NULLIF(m.ZM_CODE, N'') AS nvarchar(64))             AS zm_code,
    CAST(NULLIF(m.ACC_ASM_Code, N'') AS nvarchar(64))        AS acc_asm_code,
    CAST(NULLIF(m.ACC_ZM_CODE, N'') AS nvarchar(64))         AS acc_zm_code,
    CAST(NULLIF(m.SH_CODE, N'') AS nvarchar(64))             AS sh_code,
    CAST(NULLIF(m.BM_CODE, N'') AS nvarchar(64))             AS bm_code,
    CAST(NULLIF(m.ABM_Code, N'') AS nvarchar(64))            AS abm_code,
    CAST(NULLIF(m.ZSM_Code, N'') AS nvarchar(64))            AS zsm_code
FROM dbo.TBL_DEALER_MAPPING AS m;
GO
