-- Included by 02_fake_tenants.sql once per fake tenant after 02a (not run on its
-- own: the sqlinit glob skips 02b_*). Plan fixture DM-A / DM-B (test plan 5.2.1,
-- design 7.6). Every code, name and personal value here is synthetic:
-- phones 0000000000, emails at example.invalid, PAN/Aadhaar/GSTN/IMEI all zeros
-- or X, passwords 'not-a-password', IPs from TEST-NET-1 (192.0.2.0/24).
-- sqlcmd variables: $(TenantDb), $(TenantMarker) (A or B).
--   Same codes in both tenants; tenant B has other quantities and values.
--   Marker: LMU = 'fixture-A' / 'fixture-B'. Tables without an LMU column carry it
--   at the end of a text column: TBL_DEALER_MAPPING.BEAT_DAYS, TBL_DSR.ZM_NAME,
--   DTBL_TSE_SPP_Order_Summary.Dealer_Name.
-- Fixture clock: answer date 2026-12-11; activation and tertiary rows on days 1-10
-- of 2026-12 (MTD), 2026-11 (LMTD) and 2025-12 (last year); DLR-T002 has no
-- activation in 2025-12; stock uploaded 2026-11-29; TBL_SECONDARY_DUMP stays empty.
-- Idempotent: rows are inserted in one transaction, only while TBL_DEALER_MAPPING is empty.
SET NOCOUNT ON;
GO

IF DB_NAME() <> N'$(TenantDb)'
    THROW 50000, N'02b_fixture_data.sql must run in $(TenantDb)', 1;
GO

SET XACT_ABORT ON;

IF EXISTS (SELECT 1 FROM dbo.TBL_DEALER_MAPPING)
BEGIN
    PRINT N'$(TenantDb): fixture rows present, left unchanged';
    RETURN;
END;

DECLARE @m nchar(1) = N'$(TenantMarker)';
IF @m NOT IN (N'A', N'B')
    THROW 50000, N'TenantMarker must be A or B', 1;
DECLARE @lmu nvarchar(20) = N'fixture-' + @m;
DECLARE @isB int = CASE WHEN @m = N'B' THEN 1 ELSE 0 END;

-- Dealers: idx, code, seller (MDD or SMD), seller type, TSE, category.
DECLARE @dealer TABLE (idx int, code nvarchar(50), seller nvarchar(50), seller_type nvarchar(10), tse nvarchar(50), category nvarchar(20));
INSERT INTO @dealer VALUES
    (1, N'DLR-T001', N'MDD-T01', N'MDD', N'TSE-T01', N'Category 1'),
    (2, N'DLR-T002', N'MDD-T01', N'MDD', N'TSE-T01', N'Category 2'),
    (3, N'DLR-T003', N'SMD-T01', N'SMD', NULL,       N'Category 2'),
    (4, N'DLR-T900', N'MDD-T01', N'MDD', NULL,       NULL);         -- UnMapped

-- Month windows (first day): MTD, LMTD, last year.
DECLARE @win TABLE (first_day date);
INSERT INTO @win VALUES ('2026-12-01'), ('2026-11-01'), ('2025-12-01');

DECLARE @day TABLE (d int);
INSERT INTO @day VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9), (10);

BEGIN TRANSACTION;

-- ------------------------------------------------------------- masters
INSERT INTO dbo.TBL_SKU_MAS
    (SKU, COLOR, MODEL, Family, PRODUCT_NAME, DP, MOP, MODEL_AGE, Category, SubCategory,
     Segment, SubSegment, NetworkType, NewCategory, FocousModel, InBilledDis, LMD, LMU)
SELECT s.sku, N'Grey', N'Fake Model ' + s.n, N'Fake Family', N'Fake Phone ' + s.n,
       s.dp + 1000 * @isB, (s.dp + 1000 * @isB) * 1.1, N'New', s.category, N'Fake Sub ' + s.n,
       s.segment, N'Fake Subsegment', s.network, N'Fake New Category', s.focus, 0,
       '2026-12-01T00:00:00', @lmu
FROM (VALUES
    (N'SKU-T01', N'T01', 10000, N'Smartphone',    N'10-15K', N'5G', 1),
    (N'SKU-T02', N'T02', 15000, N'Smartphone',    N'15-20K', N'5G', 0),
    (N'SKU-T03', N'T03', 2000,  N'Feature Phone', N'0-5K',   N'4G', 0)
) AS s (sku, n, dp, category, segment, network, focus);

INSERT INTO dbo.TBL_DEALER_MAS
    (DealerCode, DealerName, DealerType, IMEI, DealerMobile, DealerEmail, CPName, PAN, GSTN, Aadhar,
     Address, Landmark, City, District, PostalCode, Latitude, Longitude, GeoAddress, AllowedDeviation,
     SF_Plus_Status, DP_Capping, KRO, NPO, GFK, AF, DF, LMD, LMU)
SELECT d.code, N'Fake Dealer ' + d.code, N'Retailer', N'000000000000000', N'0000000000',
       N'fake-' + LOWER(d.code) + N'@example.invalid', N'Fake Contact ' + d.code,
       N'XXXXX0000X', N'00XXXXX0000X0Z0', N'000000000000',
       N'1 Fake Street', N'Near Nowhere', N'Testpur', N'Test District', 0, 0, 0, N'Fake geo address', 100,
       N'No', 0, N'No', N'No', N'No', 1, 0, '2026-12-01T00:00:00', @lmu
FROM @dealer AS d;

INSERT INTO dbo.TBL_MDD_MAS
    (MDDCode, MDDName, MDDType, IMEI, MDDMobile, MDDEmail, CPName, CPMobile, MISName, MISMobile,
     PAN, GSTN, Aadhar, SecurityBalance, BaseLocation, Address, Landmark, City, District, PostalCode,
     Latitude, Longitude, GeoAddress, AllowedDeviation, Brands, AF, DF, LMD, LMU)
VALUES
    (N'MDD-T01', N'Fake MDD MDD-T01', N'MDD', N'000000000000000', N'0000000000',
     N'fake-mdd-t01@example.invalid', N'Fake Contact MDD-T01', N'0000000000', N'Fake MIS MDD-T01', N'0000000000',
     N'XXXXX0000X', N'00XXXXX0000X0Z0', N'000000000000', 100000 + 50000 * @isB, N'Testpur',
     N'2 Fake Street', N'Near Nowhere', N'Testpur', N'Test District', 0,
     0, 0, N'Fake geo address', 100, N'Fake Brand', 1, 0, '2026-12-01T00:00:00', @lmu);

INSERT INTO dbo.TBL_USER_MAS
    (USER_CODE, USER_NAME, USER_ROLE, USER_MOBILE, USER_EMAIL, USER_DESIGNATION, USER_DEPARTMENT,
     SHIFT, EMPLOYMENT_TYPE, IMEI, FCM_TOKEN, PASSWORD, AF, DF, LMD, LMU)
SELECT u.code, N'Fake User ' + u.code, u.role, N'0000000000', N'fake-' + LOWER(u.code) + N'@example.invalid',
       u.role, N'Sales', N'General', N'Permanent', N'000000000000000', N'fake-fcm-token', N'not-a-password',
       1, 0, '2026-12-01T00:00:00', @lmu
FROM (VALUES
    (N'SH-T01', N'SH'), (N'SH-T02', N'SH'), (N'BM-T01', N'BM'), (N'ZM-T01', N'ZM'), (N'ZSM-T01', N'ZSM'),
    (N'ASM-T01', N'ASM'), (N'ASM-T02', N'ASM'), (N'ABM-T01', N'ABM'), (N'SO-T01', N'SO'), (N'SO-T02', N'SO'),
    (N'TSE-T01', N'TSE'), (N'TSE-T09', N'TSE'),                     -- TSE-T09: no dealer (empty scope)
    (N'ADMIN-T01', N'Administrator'), (N'ADMIN-T02', N'Administrator')
) AS u (code, role);

-- Dealer Mapping per test plan 5.2.1; DLR-T900 deliberately has no row (UnMapped).
INSERT INTO dbo.TBL_DEALER_MAPPING
    (Dealer_Code, Dealer_Name, Dealer_Category, MDD_Code, MDD_Name, Beat_Code, Beat_Name, TSE_Code, TSE_Name,
     SMD_Code, SMD_Name, SO_Code, SO_Name, ASM_Code, ASM_Name, ZM_CODE, ZM_NAME, ACC_ASM_Code, ACC_ASM_Name,
     ACC_ZM_CODE, ACC_ZM_NAME, SH_CODE, SH_NAME, BM_CODE, BM_NAME, ABM_Code, ABM_Name, ZSM_Code, ZSM_Name, BEAT_DAYS)
SELECT r.dealer, N'Fake Dealer ' + r.dealer, d.category, r.mdd, N'Fake ' + r.mdd, r.beat, N'Fake ' + r.beat,
       r.tse, N'Fake ' + r.tse, r.smd, N'Fake ' + r.smd, r.so, N'Fake ' + r.so, r.asm, N'Fake ' + r.asm,
       r.zm, N'Fake ' + r.zm, r.acc_asm, N'Fake ' + r.acc_asm, r.acc_zm, N'Fake ' + r.acc_zm,
       r.sh, N'Fake ' + r.sh, r.bm, N'Fake ' + r.bm, r.abm, N'Fake ' + r.abm, r.zsm, N'Fake ' + r.zsm, @lmu
FROM (VALUES
    (N'DLR-T001', N'SH-T01', N'BM-T01', N'ZM-T01', N'ZSM-T01', N'ASM-T01', N'ABM-T01', N'SO-T01', N'TSE-T01', N'MDD-T01', NULL,       N'ASM-T02', N'ZM-T01', N'BEAT-T01'),
    (N'DLR-T002', N'SH-T01', N'BM-T01', N'ZM-T01', N'ZSM-T01', N'ASM-T01', NULL,       N'SO-T01', N'TSE-T01', N'MDD-T01', NULL,       N'ASM-T01', N'ZM-T01', N'BEAT-T01'),
    (N'DLR-T003', N'SH-T02', NULL,     N'ZM-T01', N'ZSM-T01', N'ASM-T02', NULL,       N'SO-T02', NULL,       NULL,       N'SMD-T01', N'ASM-T02', N'ZM-T01', N'BEAT-T02')
) AS r (dealer, sh, bm, zm, zsm, asm, abm, so, tse, mdd, smd, acc_asm, acc_zm, beat)
JOIN @dealer AS d ON d.code = r.dealer;

-- ------------------------------------------------------------- transactions
-- Activation: one row per dealer and day in each window; DLR-T002 none last year.
INSERT INTO dbo.TBL_ACTIVATION_DUMP
    ([Model No], [Tertiary Buyer Code], [Tertiary Seller Code], [Tertiary Tran Date], [Tertiary Region],
     [Tertiary State], [Tertiary City], [Product Code], [Activation Date], [Activation Type], [SMD],
     [Channel Type], [Region], [State], [City], [Qty], [VAL], [MonthYear], [LMD], [LMU], [UploadBatch])
SELECT s.SKU, d.code, d.seller, CONVERT(nvarchar(10), x.dt, 23), N'Test Region',
       N'Test State', N'Testpur', s.SKU, x.dt, N'Activated', CASE WHEN d.seller_type = N'SMD' THEN d.seller END,
       N'Retail', N'Test Region', N'Test State', N'Testpur', q.qty, q.qty * s.DP, CONVERT(nvarchar(7), x.dt, 23),
       DATEADD(day, 1, CAST(x.dt AS datetime)), @lmu, N'fixture-activation-' + CONVERT(nvarchar(7), x.dt, 23)
FROM @dealer AS d
CROSS JOIN @win AS w
CROSS JOIN @day AS n
CROSS APPLY (SELECT DATEADD(day, n.d - 1, w.first_day) AS dt) AS x
CROSS APPLY (SELECT CAST(CASE WHEN @isB = 1 THEN 2 + n.d % 4 ELSE 1 + n.d % 3 END AS bigint) AS qty) AS q
JOIN dbo.TBL_SKU_MAS AS s ON s.SKU = N'SKU-T0' + CAST((n.d + d.idx) % 3 + 1 AS nvarchar(1))
WHERE NOT (d.code = N'DLR-T002' AND w.first_day = '2025-12-01');

-- Tertiary (billing to the mapped dealers) in the same windows.
INSERT INTO dbo.TBL_TERTIARY_DUMP
    (Transaction_Type, Seller2, Seller_GSTIN, SellerType2, SellerName2, Buyer2, Buyer_GSTIN, BuyerType2, BuyerName2,
     ApprovalEmailId, INVOICEID2, INVOICEDATE2, itemid2, Quantity, Net_Value, TSECode, TSEName, BeatID,
     MonthYear, LMD, LMU, UploadBatch)
SELECT N'Sale', d.seller, N'00XXXXX0000X0Z0', d.seller_type, N'Fake ' + d.seller, d.code, N'00XXXXX0000X0Z0',
       N'Retailer', N'Fake Dealer ' + d.code, N'fake-approver@example.invalid',
       N'INV-T-' + d.code + N'-' + CONVERT(nvarchar(10), x.dt, 112), x.dt, s.SKU, q.qty, q.qty * s.DP * 0.95,
       d.tse, N'Fake ' + d.tse, N'BEAT-T01', CONVERT(nvarchar(7), x.dt, 23),
       DATEADD(day, 1, CAST(x.dt AS datetime)), @lmu, N'fixture-tertiary-' + CONVERT(nvarchar(7), x.dt, 23)
FROM @dealer AS d
CROSS JOIN @win AS w
CROSS JOIN @day AS n
CROSS APPLY (SELECT DATEADD(day, n.d - 1, w.first_day) AS dt) AS x
CROSS APPLY (SELECT CAST(CASE WHEN @isB = 1 THEN 3 + n.d % 5 ELSE 2 + n.d % 3 END AS float) AS qty) AS q
JOIN dbo.TBL_SKU_MAS AS s ON s.SKU = N'SKU-T0' + CAST((n.d + d.idx + 1) % 3 + 1 AS nvarchar(1))
WHERE d.code <> N'DLR-T900';

-- ------------------------------------------------------------- stock snapshot 2026-11-29
INSERT INTO dbo.TBL_DEALER_STOCK_DUMP
    (SellerType, SellerCode, SellerName, DealerCode, DealerName, DealerType, DealerCategory, ProductCode,
     AvblStock, TertiaryDate, MonthlySalesQty, MonthlySalesValue, LMD, LMU, UploadBatch)
SELECT d.seller_type, d.seller, N'Fake ' + d.seller, d.code, N'Fake Dealer ' + d.code, N'Retailer', d.category, s.SKU,
       CAST(CASE WHEN @isB = 1 THEN 7 + 2 * d.idx + k.i ELSE 4 + d.idx + k.i END AS nvarchar(20)),
       '2026-11-29', CAST(10 + d.idx AS nvarchar(20)), CAST((10 + d.idx) * s.DP AS nvarchar(30)),
       '2026-11-29T09:00:00', @lmu, N'fixture-dealer-stock-2026-11-29'
FROM @dealer AS d
CROSS JOIN (VALUES (1), (2), (3)) AS k (i)
JOIN dbo.TBL_SKU_MAS AS s ON s.SKU = N'SKU-T0' + CAST(k.i AS nvarchar(1));

INSERT INTO dbo.TBL_MDD_STOCK_DUMP (partnercode, PartnerName, Product_Level_4, ProductCode, Qty, LMD, LMU, UploadBatch)
SELECT N'MDD-T01', N'Fake MDD MDD-T01', s.Category, s.SKU,
       CASE WHEN @isB = 1 THEN 45 + 10 * k.i ELSE 30 + 10 * k.i END,
       '2026-11-29T09:30:00', @lmu, N'fixture-mdd-stock-2026-11-29'
FROM (VALUES (1), (2), (3)) AS k (i)
JOIN dbo.TBL_SKU_MAS AS s ON s.SKU = N'SKU-T0' + CAST(k.i AS nvarchar(1));

-- ------------------------------------------------------------- market outstanding (MOSID is IDENTITY)
INSERT INTO dbo.TBL_MARKET_OS
    (DMS_CODE, OUTLET_NAME, MS_DATE, MARKET_OS, [0-15 Days], [16-25 Days], [> 25 Days],
     PUNCH_BY_ID, PUNCH_BY_ROLE, AF, DF, LMD, LMU, LMIP)
SELECT d.code, N'Fake Dealer ' + d.code, '2026-12-10', o.total, o.total / 2, o.total / 4, o.total - o.total / 2 - o.total / 4,
       N'TSE-T01', N'TSE', 1, 0, '2026-12-10T18:00:00', @lmu, N'192.0.2.10'
FROM @dealer AS d
CROSS APPLY (SELECT CAST((CASE WHEN @isB = 1 THEN 130000 ELSE 100000 END) * d.idx AS bigint) AS total) AS o
WHERE d.code <> N'DLR-T900';

-- ------------------------------------------------------------- targets: one of 0 ("no target set")
INSERT INTO dbo.TBL_MDD_TARGET
    (MDDCode, ZMCode, ASMCode, SOCode, SecondaryTarget, TertiaryTarget, ActivationTarget,
     SecondaryTargetVol, TertiaryTargetVol, ActivationTargetVol, MonthYear, LMD, LMU)
VALUES
    (N'MDD-T01', N'ZM-T01', N'ASM-T01', N'SO-T01', 5000000 + 1000000 * @isB, 4000000 + 1000000 * @isB, 3000000 + 1000000 * @isB,
     400 + 100 * @isB, 300 + 100 * @isB, 200 + 100 * @isB, N'2026-11', '2026-11-01T00:00:00', @lmu),
    (N'MDD-T01', N'ZM-T01', N'ASM-T01', N'SO-T01', 5500000 + 1000000 * @isB, 4500000 + 1000000 * @isB, 0,
     450 + 100 * @isB, 350 + 100 * @isB, 0, N'2026-12', '2026-12-01T00:00:00', @lmu);

-- ------------------------------------------------------------- portal-style DSR: MDD-T01 counted twice (AC-E14-23)
INSERT INTO dbo.TBL_DSR (ZM_CODE, ZM_NAME, ASM_Code, ASM_Name, MDD_Code, MDD_Name,
                         SEC_MTD, TER_MTD, IMEI_MTD, IMEI_LMTD, ActTgt, SecTgt, TerTgt)
VALUES
    (N'ZM-T01', N'Fake ZM-T01 ' + @lmu, N'ASM-T01', N'Fake ASM-T01', N'MDD-T01', N'Fake MDD MDD-T01',
     900000 + 100000 * @isB, 800000 + 100000 * @isB, 700000 + 100000 * @isB, 650000 + 100000 * @isB, 0, 5500000, 4500000),
    (N'ZM-T01', N'Fake ZM-T01 ' + @lmu, N'ASM-T02', N'Fake ASM-T02', N'MDD-T01', N'Fake MDD MDD-T01',
     900000 + 100000 * @isB, 800000 + 100000 * @isB, 700000 + 100000 * @isB, 650000 + 100000 * @isB, 0, 5500000, 4500000);

-- ------------------------------------------------------------- dynamic report registry and its DTBL_* table
INSERT INTO dbo.TBL_DYNAMIC_REPORT (REPORT_TABLE_NAME, REPORT_NAME, REPORT_IN, REPORT_FOR, SerialNo, HEX, AF, DF, LMD, LMU)
VALUES (N'DTBL_TSE_SPP_Order_Summary', N'Fake SPP Order Summary', N'User', N'TSE', 1, N'#000000', 1, 0, '2026-12-01T00:00:00', @lmu);

INSERT INTO dbo.DTBL_TSE_SPP_Order_Summary (TSE_CODE, Dealer_Code, Dealer_Name, SPP_Order_Count, ABCD)
VALUES
    (N'TSE-T01', N'DLR-T001', N'Fake Dealer DLR-T001 ' + @lmu, CAST(3 + 2 * @isB AS nvarchar(10)), 1),
    (N'TSE-T01', N'DLR-T002', N'Fake Dealer DLR-T002 ' + @lmu, CAST(5 + 2 * @isB AS nvarchar(10)), 2);

COMMIT TRANSACTION;

PRINT N'$(TenantDb): fixture rows inserted (marker ' + @lmu + N')';
GO

-- ------------------------------------------------------------- dealer payouts (own batch: also fills a fixture made before)
-- M is the month of the upload (2026-12), M1 the month before and so on. Idempotent: only while the table is empty.
IF NOT EXISTS (SELECT 1 FROM dbo.TBL_DEALER_PAYOUT_LAST6_MONTH)
    INSERT INTO dbo.TBL_DEALER_PAYOUT_LAST6_MONTH (PayoutType, DealerCode, DealerName, M, M1, M2, M3, M4, M5, M6, LMD)
    SELECT t.payout_type, d.code, N'Fake Dealer ' + d.code, NULL, p.amount, p.amount * 2, p.amount, 0, NULL, p.amount, '2026-12-05T10:00:00'
    FROM (SELECT m.Dealer_Code AS code, ROW_NUMBER() OVER (ORDER BY m.Dealer_Code) AS idx FROM dbo.TBL_DEALER_MAPPING AS m) AS d
    CROSS JOIN (VALUES (N'Activation scheme'), (N'Focus model')) AS t (payout_type)
    CROSS APPLY (SELECT CAST((CASE WHEN N'$(TenantMarker)' = N'B' THEN 1300 ELSE 1000 END) * d.idx AS float) AS amount) AS p;
GO
