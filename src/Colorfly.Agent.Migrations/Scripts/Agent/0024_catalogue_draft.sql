-- Drafts of dynamic reports (FR-CAT-013; E06 sections 3.8 and 6; E14 section 3.13). The harvest writes one row per
-- revision of a registry row of the tenant; a registry row whose LMD or column list changed gets the next revision.
-- entry_yaml is the proposed report entry with its suggested markers. A published draft was only exported as YAML for a
-- catalogue PR (export_path): drafts never reach search, tools or prompts (BR-CAT-E06-20). Times are UTC.
CREATE TABLE app.catalogue_draft
(
    draft_id            uniqueidentifier NOT NULL CONSTRAINT PK_catalogue_draft PRIMARY KEY NONCLUSTERED,
    tenant_id           uniqueidentifier NOT NULL,
    registry_table_name nvarchar(128)    NOT NULL,
    report_name         nvarchar(200)    NOT NULL,
    report_in           nvarchar(50)     NULL,
    registry_lmd        datetime2(3)     NULL,
    columns_hash        char(64)         NOT NULL,
    revision            int              NOT NULL CONSTRAINT CK_catalogue_draft_revision CHECK (revision >= 1),
    entry_yaml          nvarchar(max)    NOT NULL,
    status              varchar(10)      NOT NULL
        CONSTRAINT CK_catalogue_draft_status CHECK (status IN ('draft', 'published', 'rejected', 'excluded')),
    excluded_area       varchar(20)      NULL,
    findings_json       nvarchar(max)    NOT NULL CONSTRAINT CK_catalogue_draft_findings CHECK (ISJSON(findings_json) = 1),
    reviewed_by         nvarchar(100)    NULL,
    reviewed_at         datetime2(3)     NULL,
    reason              nvarchar(500)    NULL,
    export_path         nvarchar(400)    NULL,
    created_at          datetime2(3)     NOT NULL,
    updated_at          datetime2(3)     NOT NULL,
    CONSTRAINT UQ_catalogue_draft_revision UNIQUE CLUSTERED (tenant_id, registry_table_name, revision)
);
GO

CREATE INDEX IX_catalogue_draft_status ON app.catalogue_draft (tenant_id, status);
GO
