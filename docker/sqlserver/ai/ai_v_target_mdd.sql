-- ai.v_target_mdd: monthly targets per MDD, as entered in the portal.
-- Source: dbo.TBL_MDD_TARGET
--   MonthYear, MDDCode, ASMCode, SOCode, ActivationTarget, ActivationTargetVol, TertiaryTarget, TertiaryTargetVol,
--   SecondaryTarget, SecondaryTargetVol
-- Assumptions:
--   * The columns without "Vol" are values in rupees, the "Vol" columns are units.
--   * month_year is the portal's text ('2026-12' in the fixture; format to confirm). 0 means "no target set".
--   * The table has no primary key: the view returns its rows as they are and does not add or remove any.
--   * A blank code means "no code" and is returned as NULL, as in ai.v_dealer_mapping.
CREATE OR ALTER VIEW ai.v_target_mdd
AS
SELECT
    t.MonthYear                                    AS month_year,
    CAST(NULLIF(t.MDDCode, N'') AS nvarchar(64))   AS mdd_code,
    CAST(NULLIF(t.ASMCode, N'') AS nvarchar(64))   AS asm_code,
    CAST(NULLIF(t.SOCode, N'') AS nvarchar(64))    AS so_code,
    t.ActivationTarget                             AS activation_target_value,
    t.ActivationTargetVol                          AS activation_target_volume,
    t.TertiaryTarget                               AS tertiary_target_value,
    t.TertiaryTargetVol                            AS tertiary_target_volume,
    t.SecondaryTarget                              AS secondary_target_value,
    t.SecondaryTargetVol                           AS secondary_target_volume
FROM dbo.TBL_MDD_TARGET AS t;
GO
