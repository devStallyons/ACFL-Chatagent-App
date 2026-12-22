-- Names of places and what they stand for in the data of a tenant (E06 section 3.9).
-- alias_norm is the form that names are compared in. A name can have several targets:
-- then the agent asks which one is meant. Times are UTC.
CREATE TABLE app.place_alias
(
    alias_id    uniqueidentifier NOT NULL CONSTRAINT PK_place_alias PRIMARY KEY,
    tenant_id   uniqueidentifier NOT NULL,
    alias       nvarchar(100)    NOT NULL,
    alias_norm  nvarchar(100)    COLLATE Latin1_General_100_BIN2 NOT NULL,
    language    varchar(10)      NOT NULL CONSTRAINT CK_place_alias_language CHECK (language IN ('en', 'hi', 'hinglish')),
    target_type varchar(20)      NOT NULL CONSTRAINT CK_place_alias_target_type CHECK (target_type IN ('sh_branch', 'state', 'dealer_code_prefix')),
    target_code nvarchar(40)     NOT NULL,
    label       nvarchar(100)    NULL,
    created_by  nvarchar(100)    NOT NULL,
    updated_by  nvarchar(100)    NOT NULL,
    created_at  datetime2(3)     NOT NULL,
    updated_at  datetime2(3)     NOT NULL,
    CONSTRAINT UQ_place_alias UNIQUE (tenant_id, alias_norm, target_type, target_code)
);
GO
