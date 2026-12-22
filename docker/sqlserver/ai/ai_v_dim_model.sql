-- ai.v_dim_model: model master, exactly one row per model_code.
-- Source: dbo.TBL_SKU_MAS
--   SKU, PRODUCT_NAME, Category, SubCategory, Segment, SubSegment, NetworkType, DP, MOP, FocousModel, LMD
-- Assumptions:
--   * model_code = SKU. Activation [Product Code], tertiary and secondary itemid2 and stock ProductCode hold the same code.
--   * TBL_SKU_MAS has NO primary key, so a SKU can repeat. The row with the latest LMD wins; on equal LMD the
--     columns listed in the ORDER BY decide, so the result does not depend on physical order. Joins on
--     model_code can therefore never multiply rows. Please confirm that the latest row is the valid one.
--   * A blank text means "not filled in" and is returned as NULL. A row with a blank SKU is no model and is left out.
CREATE OR ALTER VIEW ai.v_dim_model
AS
WITH ranked AS
(
    SELECT
        s.SKU, s.PRODUCT_NAME, s.Category, s.SubCategory, s.Segment, s.SubSegment, s.NetworkType, s.DP, s.MOP, s.FocousModel,
        ROW_NUMBER() OVER
        (
            PARTITION BY s.SKU
            ORDER BY s.LMD DESC, s.PRODUCT_NAME, s.DP, s.MOP, s.Category, s.SubCategory, s.Segment, s.SubSegment,
                     s.NetworkType, s.FocousModel
        ) AS row_no
    FROM dbo.TBL_SKU_MAS AS s
    WHERE s.SKU <> N''
)
SELECT
    CAST(r.SKU AS nvarchar(64))                         AS model_code,
    CAST(NULLIF(r.PRODUCT_NAME, N'') AS nvarchar(200))  AS product_name,
    NULLIF(r.Category, N'')                             AS category,
    NULLIF(r.SubCategory, N'')                          AS sub_category,
    NULLIF(r.Segment, N'')                              AS segment,
    NULLIF(r.SubSegment, N'')                           AS sub_segment,
    CAST(NULLIF(r.NetworkType, N'') AS nvarchar(100))   AS network_type,
    r.DP                                                AS dp,
    r.MOP                                               AS mop,
    r.FocousModel                                       AS focus_model
FROM ranked AS r
WHERE r.row_no = 1;
GO
