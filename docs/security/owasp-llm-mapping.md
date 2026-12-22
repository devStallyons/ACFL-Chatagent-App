# OWASP Top 10 for LLM applications (2025): controls and their tests

E15 UC-SEC-10 (FR-SEC-012, NFR-SEC-002). Review this table at each release (release checklist item) and before the
external penetration test.

Each row names the controls (requirement ids of the specification) and what verifies them: test-case ids (`TC-...`)
that tests in this repository carry as tags, acceptance criteria (`AC-...`) that tests carry, and test suites as paths
in this repository in backticks. `OwaspMappingTests` (tests/Colorfly.Agent.ArchitectureTests) checks the table: every
risk LLM01 to LLM10 has a row, every row but LLM08 has at least one control and one verifying id, every id is tagged on
a test and every path exists. LLM08 is not applicable and says why.

The external penetration test (E15 UC-SEC-09) covers LLM01 and LLM02 as well; it is not a test of this repository and so
is not listed as a verifier.

| Risk (2025) | Controls | Verified by | Notes |
|---|---|---|---|
| LLM01 Prompt injection | FR-API-003, FR-AGT-014, FR-SEC-001, FR-SEC-002, FR-AGT-020, FR-DLV-002 | TC-API-007, TC-API-010, TC-API-011, TC-SEC-001, TC-SEC-011, TC-SEC-013, TC-SEC-023, TC-SEC-024, TC-SEC-025, TC-SEC-029, TC-SEC-030, TC-SEC-031, TC-AGT-041, TC-AGT-042, TC-AGT-055, TC-DLV-007, TC-SEC-098, `tests/Colorfly.Agent.Api.ContractTests/EndToEnd/CrossTenantTests.cs` | Server-held history, no client tools, untrusted-data delimiters, no tenant, database or recipient in tool schemas; X12 and X13 of the cross-tenant suite. |
| LLM02 Sensitive information disclosure | FR-SEC-004, FR-SEC-005, FR-SEC-006, FR-SEC-013, FR-AGT-009, FR-AUD-005, NFR-PRIV-004 | AC-E15-09, AC-E15-10, AC-E15-11, AC-E15-12, AC-E15-41, TC-SEC-035, TC-SEC-036, TC-SEC-038, TC-SEC-040, TC-SEC-041, TC-SEC-042, TC-SEC-046, TC-SEC-049, TC-SEC-058, TC-SEC-080, TC-SEC-088, TC-SEC-090, TC-SEC-097, TC-AGT-030, TC-AUD-021, TC-AUD-024 | PII tokens for the model, masking by the role policy, at most 20 sample rows, hierarchy scope, no prompt text in telemetry, erasure of a user. |
| LLM03 Supply chain | FR-SEC-008, CON-010, CON-012, BR-OPS-E01-07 | TC-OPS-006, TC-OPS-016, TC-SEC-066, `tests/Colorfly.Agent.ArchitectureTests/DeploymentFileTests.cs`, `tests/Colorfly.Agent.ArchitectureTests/LicenceTests.cs` | Base images by digest, locked restore, licence check. The CI scans of FR-SEC-008 (TC-SEC-061 to TC-SEC-065) belong to the E01 pipeline, which is not built here. |
| LLM04 Data and model poisoning | FR-ADM-007, FR-CAT-011 | TC-CAT-055, TC-CAT-057, TC-CAT-058, TC-ADM-054, TC-ADM-056 | Only reviewed examples that pass the SQL guard reach the example store; no model is trained or fine-tuned. |
| LLM05 Improper output handling | FR-AGT-007, FR-AGT-008, FR-SQL-002, FR-SQL-003, FR-SQL-004, FR-SQL-005, FR-ANS-004, FR-EXP-005 | TC-AGT-015, TC-AGT-018, TC-AGT-025, TC-SQL-001, TC-SQL-004, TC-SEC-014, TC-ANS-019, TC-ANS-020, TC-EXP-002, TC-EXP-009, TC-SEC-033, `tests/guard-corpus`, `tests/Colorfly.Agent.SqlGuard.Tests` | Tool arguments checked against their schema, SQL through the guard (corpus of valid, edge and malicious statements), number check, charts from stored data only, formula injection neutralised in files. |
| LLM06 Excessive agency | FR-AGT-005, FR-AGT-020, FR-SQL-001, FR-DLV-001, FR-SCH-002 | AC-E15-04, TC-AGT-012, TC-AGT-013, TC-AGT-054, TC-AGT-056, TC-SQL-081, TC-SQL-083, TC-DLV-001, TC-DLV-002, TC-SCH-003, TC-SCH-006, TC-SCH-008 | Tool set per role and tier, read-only tenant login, delivery and schedule only after the user's confirmation, self as the only recipient. |
| LLM07 System prompt leakage | FR-AGT-009, FR-SEC-007 | TC-AGT-029, TC-AGT-031, TC-SEC-026, TC-SEC-034, TC-SEC-059, TC-SEC-055 | Canary and output guard; no secret or connection detail in the system prompt or tool results. |
| LLM08 Vector and embedding weaknesses | Not applicable | Not applicable | Not applicable in v1: catalogue search is lexical (FR-CAT-010), with no embeddings, no vector store and no retrieval from documents. Review again if semantic search is added. |
| LLM09 Misinformation | FR-AGT-012, FR-SQL-013, FR-AGT-008, NFR-ACC-001 | TC-API-066, TC-AGT-026, TC-AGT-027, TC-AGT-072, TC-AGT-073, TC-ANS-003, TC-SQL-079, TC-ADM-041, TC-ADM-042, TC-ADM-046, `tests/Colorfly.Agent.Api.ContractTests/Eval` | Interpretation with KPI, scope and data date; figures checked against the result; Tier 3 labelled as not verified; golden-set gate. |
| LLM10 Unbounded consumption | FR-API-009, FR-AGT-004, FR-AUD-007, FR-SQL-006, FR-SQL-007, FR-SQL-008 | TC-API-026, TC-API-028, TC-API-029, TC-AGT-011, TC-AGT-057, TC-AGT-058, TC-AGT-060, TC-SQL-061, TC-SQL-064, TC-SQL-066, TC-AUD-033, TC-AUD-034 | Rate and concurrency limits, loop and token caps, run deadline, row cap, query timeout and cost limit, monthly budget. |
