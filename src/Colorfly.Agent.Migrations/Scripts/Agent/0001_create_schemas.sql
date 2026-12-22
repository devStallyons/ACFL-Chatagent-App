-- Schemas of the agent database and the deployment record (E01 §6).
-- app: domain tables; audit: audit trail; ops: DbUp journal and deployments.
-- The runner creates ops before this script because DbUp's journal lives
-- there; the guard keeps the full schema set in one script. The hangfire
-- schema is installed by Hangfire's own installer after the scripts.
CREATE SCHEMA app AUTHORIZATION dbo;
GO

CREATE SCHEMA audit AUTHORIZATION dbo;
GO

IF SCHEMA_ID(N'ops') IS NULL
    EXEC(N'CREATE SCHEMA ops AUTHORIZATION dbo');
GO

CREATE TABLE ops.deployment
(
    deployment_id uniqueidentifier NOT NULL CONSTRAINT PK_deployment PRIMARY KEY,
    version       nvarchar(32)     NOT NULL,
    build_sha     char(40)         NOT NULL,
    image_digest  varchar(80)      NOT NULL,
    colour        varchar(5)       NOT NULL CONSTRAINT CK_deployment_colour CHECK (colour IN ('blue', 'green')),
    actor         nvarchar(100)    NOT NULL,
    started_at    datetime2        NOT NULL,
    finished_at   datetime2        NULL,
    outcome       varchar(16)      NOT NULL CONSTRAINT CK_deployment_outcome CHECK (outcome IN ('Succeeded', 'RolledBack', 'Failed'))
);
GO
