# `ai` views for the DBA

The agent reads a tenant database only through these views. Each script is `CREATE OR ALTER VIEW`, can be run again at any time, and starts with a comment that lists its source columns and assumptions. Please review them: the mappings were derived from table and column names, because the portal's view and procedure code was not available.

In development, `docker/sqlserver/init/05_ai_views.sql` applies them to both fake tenants.

## Before you run them

1. Schema `ai`, owned by `dbo`. The views rely on ownership chaining, so the agent's login needs no right on the `dbo` tables.
2. Role `ai_reader` with `GRANT SELECT ON SCHEMA::ai` only, and the agent's login as its member.

## Scripts, in order

| # | Script | View | Built from | Columns |
|---|---|---|---|---|
| 1 | `ai_v_dealer_mapping.sql` | `ai.v_dealer_mapping` | `TBL_DEALER_MAPPING` | `dealer_code` (unique), `dealer_category`, `mdd_code`, `beat_code`, `tse_code`, `smd_code`, `so_code`, `asm_code`, `zm_code`, `acc_asm_code`, `acc_zm_code`, `sh_code`, `bm_code`, `abm_code`, `zsm_code` |
| 2 | `ai_v_dim_model.sql` | `ai.v_dim_model` | `TBL_SKU_MAS` | `model_code` (unique), `product_name`, `category`, `sub_category`, `segment`, `sub_segment`, `network_type`, `dp`, `mop`, `focus_model` |
| 3 | `ai_v_kpi_daily.sql` | `ai.v_kpi_daily` | `TBL_ACTIVATION_DUMP`, `TBL_TERTIARY_DUMP`, `TBL_SECONDARY_DUMP` | `kpi_date`, `dealer_code`, `mdd_code`, `model_code` (together unique), `activation_qty`, `activation_value`, `tertiary_qty`, `tertiary_value`, `secondary_qty`, `secondary_value` |
| 4 | `ai_v_stock_dealer.sql` | `ai.v_stock_dealer` | `TBL_DEALER_STOCK_DUMP`, `ai.v_dim_model` | `snapshot_date`, `dealer_code`, `model_code` (together unique), `stock_qty`, `stock_value` |
| 5 | `ai_v_stock_mdd.sql` | `ai.v_stock_mdd` | `TBL_MDD_STOCK_DUMP`, `ai.v_dim_model` | `snapshot_date`, `mdd_code`, `model_code` (together unique), `stock_qty`, `stock_value` |
| 6 | `ai_v_target_mdd.sql` | `ai.v_target_mdd` | `TBL_MDD_TARGET` | `month_year`, `mdd_code`, `asm_code`, `so_code`, and `activation_`, `tertiary_` and `secondary_` `target_value` and `target_volume` |
| 7 | `ai_v_market_os.sql` | `ai.v_market_os` | `TBL_MARKET_OS` | `os_date`, `dealer_code`, `market_os`, `os_0_15_days`, `os_16_25_days`, `os_over_25_days` |
| 8 | `ai_v_dealer_day.sql` | `ai.v_dealer_day` | `ai.v_dealer_mapping`, `ai.v_kpi_daily` | `day_date`, `dealer_code` (together unique), `has_activation` |
| 9 | `ai_v_dealer_payout.sql` | `ai.v_dealer_payout` | `TBL_DEALER_PAYOUT_LAST6_MONTH` | `month_year`, `dealer_code`, `payout_type` (together unique), `payout_amount` |
| 10 | `ai_user_scope.sql` | `ai.user_scope` | `TBL_USER_MAS`, `TBL_DEALER_MAPPING` | `user_code`, `role`, `dealer_code`, `mdd_code`, `is_accessory`, `node_level`, `node_code` |
| 11 | `ai_data_freshness.sql` | `ai.data_freshness` | all dump tables, `TBL_MARKET_OS`, `TBL_MDD_TARGET`, `TBL_DEALER_PAYOUT_LAST6_MONTH` | `dataset` (unique), `as_of_date`, `source` |
| 12 | `ai_v_dynamic_report_registry.sql` | `ai.v_dynamic_report_registry` | `TBL_DYNAMIC_REPORT` | `report_table_name`, `report_name`, `report_in`, `serial_no`, `hex`, `af`, `df`, `lmd` |
| 13 | `ai_v_dynamic_report_columns.sql` | `ai.v_dynamic_report_columns` | `sys.tables`, `sys.columns` for `DTBL_*` | `table_name`, `column_name`, `ordinal_position`, `sql_type` |

Script 2 must run before 4 and 5, and scripts 1 and 3 before 8. The columns of `ai.user_scope` and `ai.data_freshness` are fixed by the specification (E15 §6.3, E06 §6.1); please do not rename them.

## Metadata grant for dynamic reports

SQL Server shows a table's columns only to logins with a right on that table. Script 13 therefore grants `VIEW DEFINITION` on each `dbo.DTBL_*` table to `ai_reader`. This shows the table's structure, not its rows: `SELECT` on the table stays denied. Run script 13 again whenever the portal creates or re-creates a `DTBL_*` table.

## Who sees what: `ai.user_scope`

- An employee's role comes from `TBL_USER_MAS.USER_ROLE` through the role mapping list at the top of `ai_user_scope.sql`. **That list is the only part to edit** when the real portal role names are known. It now holds the names `SH`, `BM`, `ZM`, `ZSM`, `ASM`, `ABM`, `SO`, `TSE`.
- The employee sees the dealers whose Dealer Mapping column of that role holds the user's code. `ACC_ASM_Code` (for ASM) and `ACC_ZM_CODE` (for ZM) add rows with `is_accessory = 1`.
- MDD and SMD accounts see the dealers under `MDD_Code` and `SMD_Code`. A dealer sees its own code. Each account has one spelling per role in `user_code`, `mdd_code` and `node_code`, even if its mapping rows are written differently: without trailing blanks, and the first in binary order of the spellings the database collation treats as equal (`MDD-1` before `mdd-1`). Codes the collation treats as different stay separate accounts.
- No rows: a role that is not in the list, `Administrator`, a blank code, a code longer than 64 characters, or a portal role listed with two different agent roles.
- A user with a mapped role and no dealer gets one row with `dealer_code` NULL. The agent treats it as "no area" and refuses.

### Open points on scope

Please answer these before production. The views do not decide them silently; the current behaviour is stated.

| # | Question | Current behaviour |
|---|---|---|
| 1 | `TBL_USER_MAS.AF` and `DF` look like "active" and "deleted" flags. Must inactive or deleted users lose access? The same for the flags in `TBL_DEALER_MAS` and `TBL_MDD_MAS`. | Flags are **not** applied: a deactivated user who is still in Dealer Mapping keeps the scope. |
| 2 | Can one code be an employee and also an MDD, SMD or dealer code? | The code gets separate rows for each role. Every reader must filter on `user_code` **and** `role`. |
| 3 | Does Dealer Mapping hold placeholder codes such as `NA`, `VACANT` or `0`? | A placeholder in `MDD_Code` or `SMD_Code` is treated as an account that sees all its dealers. Placeholders in employee columns match nothing unless such a user exists. |
| 4 | Upper and lower case, blanks | Compared with the database collation. Under a case-insensitive collation `asm-1`, `ASM-1` and `ASM-1 ` are the same code; a leading blank makes a code different. An employee's `user_code` is the spelling in `TBL_USER_MAS`; an MDD, SMD or dealer account has the one spelling described above, which can differ from the spelling in `TBL_MDD_MAS`. |
| 5 | Do ABM and ZSM users need accessory rows? E15 (BR-SEC-E15-18) names `ASM`/`ABM` and `ZM`/`ZSM`; the approved design names ASM and ZM only. | Only ASM and ZM get them (the narrower reading). |
| 6 | Which MDD-level figures (MDD stock, MDD targets) may an employee see? An MDD also serves dealers outside one ASM's or SO's area. | `mdd_code` is NULL for employees, so they get no MDD-level scope. |
| 7 | What may an MDD or SMD account with no mapped dealers see? | It gets no scope row, because accounts are read from Dealer Mapping only. The agent would refuse such an MDD even its own stock and targets. To be decided with E15. |

## Other assumptions to confirm

- **Model key:** `TBL_SKU_MAS.SKU` equals activation `Product Code` (not `Model No`), tertiary and secondary `itemid2`, and stock `ProductCode`.
- **Blank codes:** a blank code in the dumps, the mapping or the model master means "no code". The views return NULL for it, so a report shows one "UnMapped" or "Not in model list" group.
- **Duplicate SKUs:** `TBL_SKU_MAS` has no primary key. `ai.v_dim_model` keeps one row per SKU: the latest `LMD`, then a fixed column order. Stock value uses that row, so a duplicate SKU cannot multiply stock.
- **Dealer and MDD in the dumps:** activation uses `Tertiary Buyer Code` and `Tertiary Seller Code`; tertiary uses `Buyer2` and `Seller2`.
- **Secondary** is read as billing into the MDD (decision DR-0218, still open): `Buyer2` is the MDD and `dealer_code` is NULL. The table is empty today.
- **Returns and repeats:** every dump row counts, negative rows included. No row is dropped by `Activation Type` or `Transaction_Type`.
- **Uploading a file again (please answer before production):** does the portal replace the earlier rows or append to them when a stock or dump file is uploaded again, and can `UploadBatch` identify a re-upload? The views count every row, so appended rows would be counted twice: in the activation, tertiary and secondary figures, and in stock when both uploads have the same date.
- **Unreadable quantities in secondary:** `Quantity` is text. Text that is not a number is ignored, and `secondary_qty` is NULL when a key has secondary rows but no readable quantity; `secondary_value` keeps its amount. Without secondary rows it is 0. NULL in a numeric column of the dumps adds nothing.
- **Stock date** is the upload date (`LMD`). `AvblStock` with 11 or more characters is the IMEI or serial number of one device and counts as one unit. Otherwise it is a quantity as text; a value that is not a plain number is ignored, and the quantity is NULL when nothing is readable.
- **Freshness:** activation, tertiary, secondary and market outstanding use their business date. Stock, targets and payouts use the upload date. `stock_spd`, `spd_os`, `investment`, `ledger` and `price_list` stay NULL until their views exist.
- **`TBL_MARKET_OS.AF` and `DF`** are not applied.
- **Payout months:** `TBL_DEALER_PAYOUT_LAST6_MONTH` has the amounts of seven months side by side. `ai.v_dealer_payout` reads `M` as the month of the upload (`LMD`), `M1` as the month before and so on, and takes the newest upload when a dealer, type and month come twice. Is that how the portal fills it? The payout date in `ai.data_freshness` is the upload day.
- **Dealers over time:** `TBL_DEALER_MAPPING` has no date, so `ai.v_dealer_day` uses today's mapping for every day from 1 April 2015 to today (Indian time). Does the portal keep the date a dealer was mapped or removed (for example in `TBL_DEALER_MAS`)? Then past months could count the dealers of that time.
- **Personal data:** names, phones, emails, addresses, tax numbers, IMEIs, passwords and coordinates are not in any view. `TBL_DYNAMIC_REPORT.LMU` and `REPORT_FOR` are left out because they may hold personal data.

## Performance

In the schema export the dump tables have no index. `ai.data_freshness` and every period query scan them in full. Please consider an index on `TBL_ACTIVATION_DUMP ([Activation Date])` and `TBL_TERTIARY_DUMP (INVOICEDATE2)` with the columns used by `ai.v_kpi_daily` included, and on `LMD` of the stock dumps.
