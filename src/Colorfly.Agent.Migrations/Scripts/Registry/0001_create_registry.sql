-- Tenant registry (E02 §6.1, DATA-001). Times are ISO-8601 UTC text
-- (yyyy-MM-ddTHH:mm:ss.fffZ). Rows are never removed, so that an identifier is
-- never used again (BR-TEN-003); a Deleted row holds no credentials.
CREATE TABLE tenant
(
    tenant_id                    TEXT    PRIMARY KEY NOT NULL CHECK (length(tenant_id) = 36),
    identifier                   TEXT    NOT NULL UNIQUE CHECK (length(identifier) = 29),
    display_name                 TEXT    NOT NULL CHECK (length(display_name) BETWEEN 1 AND 100),
    status                       TEXT    NOT NULL CHECK (status IN ('Enabled', 'Disabled', 'Deleted')),
    status_reason                TEXT    NULL,
    sql_host                     TEXT    NOT NULL,
    sql_port                     INTEGER NOT NULL DEFAULT 1433 CHECK (sql_port BETWEEN 1 AND 65535),
    sql_database                 TEXT    NOT NULL,
    sql_auth_type                TEXT    NOT NULL DEFAULT 'SqlLogin' CHECK (sql_auth_type = 'SqlLogin'),
    sql_username                 TEXT    NOT NULL,
    sql_password_enc             BLOB    NULL CHECK (status = 'Deleted' OR sql_password_enc IS NOT NULL),
    sql_encrypt_mode             TEXT    NOT NULL CHECK (sql_encrypt_mode IN ('Strict', 'Mandatory')),
    sql_host_name_in_certificate TEXT    NULL,
    secret_hash_current          TEXT    NULL CHECK (status = 'Deleted' OR secret_hash_current IS NOT NULL),
    secret_hash_previous         TEXT    NULL,
    previous_valid_until         TEXT    NULL,
    secret_set_at                TEXT    NULL,
    settings_json                TEXT    NOT NULL DEFAULT '{}' CHECK (json_valid(settings_json)),
    last_test_at                 TEXT    NULL,
    last_test_result             TEXT    NULL CHECK (last_test_result IS NULL OR json_valid(last_test_result)),
    created_at                   TEXT    NOT NULL,
    updated_at                   TEXT    NOT NULL,
    created_by                   TEXT    NOT NULL,
    updated_by                   TEXT    NOT NULL,
    deleted_at                   TEXT    NULL,
    row_version                  INTEGER NOT NULL DEFAULT 1
);

-- One registration per database, so no two tenants share a pool (BR-TEN-E02-11).
CREATE UNIQUE INDEX ux_tenant_db ON tenant (lower(sql_host), sql_port, lower(sql_database)) WHERE status <> 'Deleted';

CREATE UNIQUE INDEX ux_tenant_name ON tenant (lower(display_name)) WHERE status <> 'Deleted';

CREATE TABLE registry_meta
(
    key   TEXT PRIMARY KEY NOT NULL,
    value TEXT NOT NULL
);

INSERT INTO registry_meta (key, value)
VALUES ('generation', '1'),
       ('created_at', strftime('%Y-%m-%dT%H:%M:%fZ', 'now')),
       ('app_name', 'colorfly-aiagent');
