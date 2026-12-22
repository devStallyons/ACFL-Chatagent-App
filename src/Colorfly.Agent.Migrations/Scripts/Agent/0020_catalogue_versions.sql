-- Published catalogue versions (E14 sections 3.3 and 6, E06 sections 3.4 and 3.5). A version is
-- <semver>+<gitsha7>.<sha256-12 of the bundle> (E06 section 7.3); bundles are immutable and kept. At most one
-- version is Active (the filtered unique index), and activation swaps it in one transaction. Times are UTC.
CREATE TABLE app.catalogue_version
(
    version         varchar(64)    NOT NULL CONSTRAINT PK_catalogue_version PRIMARY KEY,
    semver          varchar(20)    NOT NULL,
    git_sha         varchar(40)    NOT NULL,
    bundle          varbinary(max) NOT NULL,
    sha256          binary(32)     NOT NULL,
    status          varchar(10)    NOT NULL CONSTRAINT CK_catalogue_version_status CHECK (status IN ('Validated', 'Active', 'Retired')),
    entries_json    nvarchar(1000) NOT NULL CONSTRAINT CK_catalogue_version_entries CHECK (ISJSON(entries_json) = 1),
    validation_json nvarchar(max)  NULL CONSTRAINT CK_catalogue_version_validation CHECK (validation_json IS NULL OR ISJSON(validation_json) = 1),
    published_by    nvarchar(100)  NOT NULL,
    published_at    datetime2(3)   NOT NULL,
    activated_by    nvarchar(100)  NULL,
    activated_at    datetime2(3)   NULL
);

CREATE UNIQUE INDEX UX_catalogue_version_active ON app.catalogue_version (status) WHERE status = 'Active';
CREATE INDEX IX_catalogue_version_published ON app.catalogue_version (published_at);
GO

-- Every publish attempt, also the rejected ones that store no version (E06 catalogue_publication).
CREATE TABLE app.catalogue_publication
(
    publication_id uniqueidentifier NOT NULL CONSTRAINT PK_catalogue_publication PRIMARY KEY NONCLUSTERED,
    version        varchar(64)      NULL,
    bundle_sha256  char(64)         NOT NULL,
    outcome        varchar(10)      NOT NULL CONSTRAINT CK_catalogue_publication_outcome CHECK (outcome IN ('active', 'validated', 'rejected')),
    errors_json    nvarchar(max)    NOT NULL CONSTRAINT CK_catalogue_publication_errors CHECK (ISJSON(errors_json) = 1),
    published_by   nvarchar(100)    NOT NULL,
    published_at   datetime2(3)     NOT NULL
);

CREATE CLUSTERED INDEX IX_catalogue_publication_published ON app.catalogue_publication (published_at);
GO

-- Per-tenant overrides of entries (FR-CAT-008): on or off, extra synonyms, extra value synonyms. Never SQL,
-- roles or columns. Kept while the tenant exists.
CREATE TABLE app.catalogue_tenant_override
(
    tenant_id           uniqueidentifier NOT NULL,
    entry_id            varchar(64)      NOT NULL,
    entry_kind          varchar(16)      NOT NULL CONSTRAINT CK_catalogue_tenant_override_kind CHECK (entry_kind IN ('report', 'metric', 'dimension')),
    enabled             bit              NULL,
    synonyms_json       nvarchar(4000)   NULL CONSTRAINT CK_catalogue_tenant_override_synonyms CHECK (synonyms_json IS NULL OR ISJSON(synonyms_json) = 1),
    value_synonyms_json nvarchar(4000)   NULL CONSTRAINT CK_catalogue_tenant_override_values CHECK (value_synonyms_json IS NULL OR ISJSON(value_synonyms_json) = 1),
    updated_by          nvarchar(100)    NOT NULL,
    updated_at          datetime2(3)     NOT NULL,
    CONSTRAINT PK_catalogue_tenant_override PRIMARY KEY (tenant_id, entry_id)
);
GO
