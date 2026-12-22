-- ai.user_scope: which dealers (and MDD accounts) each user may see. SECURITY: the agent filters every answer with it.
-- Contract: FSD E15 section 6.3 (DATA-009). Codes only, no names, phones or emails.
-- Sources: dbo.TBL_USER_MAS (USER_CODE, USER_ROLE) and dbo.TBL_DEALER_MAPPING (Dealer_Code and the role columns below).
--
-- >>> ROLE MAPPING LIST (role_map below): portal USER_ROLE -> agent role. This list is the only part to edit. <<<
--   * The left names are the role names seen in the portal; replace or extend them with the real values of TBL_USER_ROLE.
--   * Allowed agent roles: SH, BM, ZM, ZSM, ASM, ABM, SO, TSE. Anything else gives no rows.
--   * A portal role that is not listed gives no rows. 'Administrator' is left out on purpose: the agent accepts
--     ADMIN only for codes on its own allow-list and needs no rows here.
--   * A portal role listed with two different agent roles gives no rows.
--
-- Rows:
--   employee roles  the dealers whose mapping column of that role holds the user's code; ACC_ASM_Code (for ASM) and
--                   ACC_ZM_CODE (for ZM) give rows with is_accessory = 1. A user with a mapped role and no dealer
--                   gets one row with dealer_code NULL (empty scope, the agent refuses the run).
--   MDD, SMD        one row per dealer under the account in MDD_Code / SMD_Code, with the account in mdd_code.
--   DEALER          one row for each dealer's own code.
--   mdd_code is NULL for employee roles and dealers: an MDD account also serves dealers outside an ASM's or SO's area.
--   node_level, node_code: the user's own role and code.
--
-- Matching rules (fail closed):
--   * Blank codes and codes longer than 64 characters never match.
--   * Codes and role names are compared with the database collation: upper and lower case and trailing blanks are
--     equal under a case-insensitive collation, leading blanks are not.
--   * user_code of an employee is the spelling in TBL_USER_MAS. An MDD, SMD or dealer account gets one spelling per
--     role in user_code, node_code and (MDD, SMD) mdd_code, however its mapping rows are written: without trailing
--     blanks, and of the spellings the collation treats as equal the first in binary order (MDD-1 before mdd-1).
--     Codes the collation treats as different are never merged.
--
-- Open points for the client and the DBA (README.md, "Open points on scope"): AF/DF flags are NOT applied; a code
-- used for an employee and for an MDD, SMD or dealer gets rows for both roles, so the reader must always filter
-- on user_code AND role; ABM and ZSM get no accessory rows.
CREATE OR ALTER VIEW ai.user_scope
AS
WITH role_map AS
(
    SELECT v.portal_role, MIN(v.scope_role) AS scope_role
    FROM (VALUES
        (N'SH',  'SH'),
        (N'BM',  'BM'),
        (N'ZM',  'ZM'),
        (N'ZSM', 'ZSM'),
        (N'ASM', 'ASM'),
        (N'ABM', 'ABM'),
        (N'SO',  'SO'),
        (N'TSE', 'TSE')
    ) AS v (portal_role, scope_role)
    GROUP BY v.portal_role
    HAVING MIN(v.scope_role) = MAX(v.scope_role)
),
employee AS
(
    SELECT CAST(u.USER_CODE AS nvarchar(64)) AS user_code, r.scope_role
    FROM dbo.TBL_USER_MAS AS u
    JOIN role_map AS r ON r.portal_role = u.USER_ROLE
    WHERE u.USER_CODE <> N''
      AND r.scope_role IN ('SH', 'BM', 'ZM', 'ZSM', 'ASM', 'ABM', 'SO', 'TSE')
),
dealer_node AS
(
    SELECT
        CAST(m.Dealer_Code AS nvarchar(64)) AS dealer_code,
        n.scope_role,
        CAST(n.node_code AS nvarchar(64))   AS node_code,
        n.is_accessory
    FROM dbo.TBL_DEALER_MAPPING AS m
    CROSS APPLY (VALUES
        ('SH',     m.SH_CODE,      0),
        ('BM',     m.BM_CODE,      0),
        ('ZM',     m.ZM_CODE,      0),
        ('ZSM',    m.ZSM_Code,     0),
        ('ASM',    m.ASM_Code,     0),
        ('ABM',    m.ABM_Code,     0),
        ('SO',     m.SO_Code,      0),
        ('TSE',    m.TSE_Code,     0),
        ('ASM',    m.ACC_ASM_Code, 1),
        ('ZM',     m.ACC_ZM_CODE,  1),
        ('MDD',    m.MDD_Code,     0),
        ('SMD',    m.SMD_Code,     0),
        ('DEALER', m.Dealer_Code,  0)
    ) AS n (scope_role, node_code, is_accessory)
    WHERE m.Dealer_Code <> N''
      AND n.node_code <> N''
      AND LEN(n.node_code) <= 64
),
account AS
(
    -- MDD and SMD accounts and dealers: the code in Dealer Mapping is the user code. The partition compares with the
    -- database collation, the order is binary, so every row of an account gets the same spelling.
    SELECT
        FIRST_VALUE(RTRIM(d.node_code)) OVER (
            PARTITION BY d.scope_role, d.node_code
            ORDER BY RTRIM(d.node_code) COLLATE Latin1_General_BIN2) AS user_code,
        d.scope_role,
        d.dealer_code,
        d.is_accessory
    FROM dealer_node AS d
    WHERE d.scope_role IN ('MDD', 'SMD', 'DEALER')
),
scope_row AS
(
    -- Employees; the left join keeps a user without dealers as one empty-scope row.
    SELECT e.user_code, e.scope_role, d.dealer_code, CAST(NULL AS nvarchar(64)) AS mdd_code, ISNULL(d.is_accessory, 0) AS is_accessory
    FROM employee AS e
    LEFT JOIN dealer_node AS d ON d.scope_role = e.scope_role AND d.node_code = e.user_code

    UNION ALL

    SELECT a.user_code, a.scope_role, a.dealer_code, CASE WHEN a.scope_role IN ('MDD', 'SMD') THEN a.user_code END, a.is_accessory
    FROM account AS a
)
SELECT
    s.user_code                           AS user_code,
    CAST(s.scope_role AS varchar(8))      AS role,
    s.dealer_code                         AS dealer_code,
    s.mdd_code                            AS mdd_code,
    CAST(s.is_accessory AS bit)           AS is_accessory,
    CAST(s.scope_role AS varchar(8))      AS node_level,
    s.user_code                           AS node_code
FROM scope_row AS s;
GO
