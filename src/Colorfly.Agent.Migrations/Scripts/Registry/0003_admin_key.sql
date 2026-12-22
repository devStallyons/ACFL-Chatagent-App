-- Admin API keys (E14 sections 3.1 and 6, BR-ADM-E14-02), in the registry file so that the
-- CLI and the admin API work when the agent database is down (DR-0151). The key itself is
-- never stored: secret_hash is HMAC-SHA256(Admin:KeyPepper, secret). Times as in tenant.
-- Number 0003: 0002 is taken by the TrustServerCertificate column of the tenants.
CREATE TABLE admin_key
(
    key_id       TEXT PRIMARY KEY NOT NULL CHECK (length(key_id) = 8),
    name         TEXT NOT NULL CHECK (length(name) BETWEEN 1 AND 100),
    secret_hash  BLOB NOT NULL CHECK (length(secret_hash) = 32),
    created_at   TEXT NOT NULL,
    created_by   TEXT NOT NULL,
    last_used_at TEXT NULL,
    revoked_at   TEXT NULL,
    revoked_by   TEXT NULL
);

-- The name is the actor of every call made with the key, so it must be unambiguous.
CREATE UNIQUE INDEX ux_admin_key_name ON admin_key (lower(name)) WHERE revoked_at IS NULL;
