-- Delivery by email and WhatsApp (E10 section 6), the confirmation cards of E03 and the dedup of admin alerts
-- (E13). Times are UTC. Addresses are only stored as Data Protection ciphertext, an HMAC for lookups and a masked
-- form (DATA-006); no column holds a plain address.

-- Verified recipients of a user (E14 owns the maintenance, E10 reads them and records opt-outs).
CREATE TABLE app.contact
(
    contact_id             uniqueidentifier NOT NULL CONSTRAINT PK_contact PRIMARY KEY,
    tenant_id              uniqueidentifier NOT NULL,
    user_id                nvarchar(128)  COLLATE Latin1_General_100_BIN2 NOT NULL,
    channel                varchar(10)    NOT NULL CONSTRAINT CK_contact_channel CHECK (channel IN ('email', 'whatsapp')),
    address_enc            varbinary(512) NOT NULL,
    address_hash           binary(32)     NOT NULL,
    address_masked         nvarchar(64)   NOT NULL,
    verified_at            datetime2(3)   NULL,
    verify_method          varchar(20)    NULL,
    opt_in_at              datetime2(3)   NULL,
    opt_in_source          nvarchar(100)  NULL,
    opt_in_wording_version varchar(20)    NULL,
    opt_out_at             datetime2(3)   NULL,
    opt_out_source         varchar(20)    NULL CONSTRAINT CK_contact_opt_out_source CHECK (opt_out_source IN ('stop_keyword', 'quick_reply', 'admin')),
    status                 varchar(10)    NOT NULL CONSTRAINT CK_contact_status CHECK (status IN ('Active', 'Inactive')),
    approved_by            nvarchar(128)  NULL,
    created_at             datetime2(3)   NOT NULL,
    created_by             nvarchar(128)  NOT NULL,
    updated_at             datetime2(3)   NOT NULL,
    CONSTRAINT UQ_contact_address UNIQUE (tenant_id, user_id, channel, address_hash)
);

CREATE INDEX IX_contact_owner ON app.contact (tenant_id, user_id, channel);

-- Inbound WhatsApp numbers and STOP are looked up by hash, in all tenants.
CREATE INDEX IX_contact_hash ON app.contact (address_hash);
GO

-- A proposal the user approves or rejects (E03 section 6, BR-DLV-003). The payload is what the owning module needs.
CREATE TABLE app.confirmation
(
    confirmation_id varchar(30)   COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT PK_confirmation PRIMARY KEY,
    tenant_id       uniqueidentifier NOT NULL,
    user_id         nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
    role            varchar(16)   NOT NULL,
    run_id          nvarchar(64)  COLLATE Latin1_General_100_BIN2 NULL,
    thread_id       nvarchar(64)  COLLATE Latin1_General_100_BIN2 NULL,
    kind            varchar(16)   NOT NULL CONSTRAINT CK_confirmation_kind CHECK (kind IN ('delivery', 'schedule', 'stopSchedule')),
    payload_json    nvarchar(max) NOT NULL CONSTRAINT CK_confirmation_payload CHECK (ISJSON(payload_json) = 1),
    status          varchar(10)   NOT NULL CONSTRAINT CK_confirmation_status CHECK (status IN ('Pending', 'Approved', 'Rejected', 'Expired', 'Failed')),
    decided_at      datetime2(3)  NULL,
    result_json     nvarchar(max) NULL CONSTRAINT CK_confirmation_result CHECK (ISJSON(result_json) = 1),
    created_at      datetime2(3)  NOT NULL,
    expires_at      datetime2(3)  NOT NULL
);

CREATE INDEX IX_confirmation_owner ON app.confirmation (tenant_id, user_id, created_at);
CREATE INDEX IX_confirmation_pending ON app.confirmation (expires_at) WHERE status = 'Pending';
GO

-- One message to one recipient (E10 section 6 and 8). The status only moves along the state machine of E10 section 8;
-- the conditional updates of the code keep it so.
CREATE TABLE app.delivery
(
    delivery_id        uniqueidentifier NOT NULL CONSTRAINT PK_delivery PRIMARY KEY,
    tenant_id          uniqueidentifier NOT NULL,
    user_id            nvarchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
    run_id             nvarchar(64)  COLLATE Latin1_General_100_BIN2 NULL,
    schedule_id        uniqueidentifier NULL,
    schedule_run_id    uniqueidentifier NULL,
    confirmation_id    varchar(30)   COLLATE Latin1_General_100_BIN2 NULL,
    channel            varchar(10)   NOT NULL CONSTRAINT CK_delivery_channel CHECK (channel IN ('email', 'whatsapp')),
    contact_id         uniqueidentifier NOT NULL,
    recipient_masked   nvarchar(64)  NOT NULL,
    file_id            varchar(30)   COLLATE Latin1_General_100_BIN2 NULL,
    mode               varchar(16)   NOT NULL CONSTRAINT CK_delivery_mode CHECK (mode IN ('attachment', 'link', 'document', 'template_link', 'template')),
    template_name      varchar(64)   NULL,
    template_language  varchar(8)    NULL,
    language           varchar(8)    NOT NULL,
    content_json       nvarchar(max) NOT NULL CONSTRAINT CK_delivery_content CHECK (ISJSON(content_json) = 1),
    status             varchar(16)   NOT NULL CONSTRAINT CK_delivery_status
        CHECK (status IN ('Queued', 'Sending', 'RetryScheduled', 'Sent', 'Delivered', 'Read', 'Failed', 'Cancelled')),
    status_reason      varchar(40)   NULL,
    provider           varchar(10)   NOT NULL CONSTRAINT CK_delivery_provider CHECK (provider IN ('ses', 'smtp', 'whatsapp')),
    provider_msg_id    nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
    media_id           nvarchar(64)  NULL,
    media_uploaded_at  datetime2(3)  NULL,
    attempts           tinyint       NOT NULL CONSTRAINT DF_delivery_attempts DEFAULT 0,
    next_attempt_at    datetime2(3)  NULL,
    idempotency_key    varchar(80)   COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT UQ_delivery_idempotency UNIQUE,
    ambiguous_retry    bit           NOT NULL CONSTRAINT DF_delivery_ambiguous DEFAULT 0,
    last_error_code    varchar(40)   NULL,
    last_error_message nvarchar(500) NULL,
    created_at         datetime2(3)  NOT NULL,
    sent_at            datetime2(3)  NULL,
    delivered_at       datetime2(3)  NULL,
    read_at            datetime2(3)  NULL,
    failed_at          datetime2(3)  NULL,
    updated_at         datetime2(3)  NOT NULL
);

CREATE UNIQUE INDEX UX_delivery_provider_msg ON app.delivery (provider_msg_id) WHERE provider_msg_id IS NOT NULL;

-- The daily limits of a user and a tenant (BR-DLV-E10-07).
CREATE INDEX IX_delivery_owner ON app.delivery (tenant_id, created_at) INCLUDE (user_id, status);

-- Queued and waiting WhatsApp deliveries of a contact are cancelled by a STOP.
CREATE INDEX IX_delivery_contact ON app.delivery (contact_id) INCLUDE (status, channel);
GO

-- Every change of status, append-only.
CREATE TABLE app.delivery_event
(
    delivery_id uniqueidentifier NOT NULL CONSTRAINT FK_delivery_event_delivery REFERENCES app.delivery (delivery_id),
    tenant_id   uniqueidentifier NOT NULL,
    seq         int           NOT NULL,
    at          datetime2(3)  NOT NULL,
    from_status varchar(16)   NULL,
    to_status   varchar(16)   NOT NULL,
    source      varchar(10)   NOT NULL CONSTRAINT CK_delivery_event_source CHECK (source IN ('api', 'job', 'webhook', 'admin')),
    detail      nvarchar(500) NULL,
    CONSTRAINT PK_delivery_event PRIMARY KEY (delivery_id, seq)
);
GO

-- The 24-hour customer-service window of a WhatsApp number (BR-DLV-E10-14). Not per tenant: one platform number.
CREATE TABLE app.wa_window
(
    phone_hash         binary(32)   NOT NULL CONSTRAINT PK_wa_window PRIMARY KEY,
    last_inbound_at    datetime2(3) NOT NULL,
    last_auto_reply_at datetime2(3) NULL
);

-- A STOP from a number that is no contact (BR-DLV-E10-13).
CREATE TABLE app.wa_suppression
(
    phone_hash    binary(32)   NOT NULL CONSTRAINT PK_wa_suppression PRIMARY KEY,
    suppressed_at datetime2(3) NOT NULL,
    source        varchar(20)  NOT NULL
);

-- What Meta says about each template, and whether it is paused here (BR-DLV-E10-24, -27).
CREATE TABLE app.wa_template
(
    name             varchar(64)  NOT NULL,
    language         varchar(8)   NOT NULL,
    category         varchar(20)  NOT NULL,
    status           varchar(20)  NOT NULL,
    paused           bit          NOT NULL CONSTRAINT DF_wa_template_paused DEFAULT 0,
    paused_reason    varchar(60)  NULL,
    meta_template_id varchar(40)  NULL,
    version          varchar(10)  NULL,
    last_synced_at   datetime2(3) NOT NULL,
    CONSTRAINT PK_wa_template PRIMARY KEY (name, language)
);

-- Events of the webhook that were already handled (E10 section 3.4 step 3), kept 7 days.
CREATE TABLE app.webhook_receipt
(
    event_key   varchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT PK_webhook_receipt PRIMARY KEY,
    received_at datetime2(3) NOT NULL
);
GO

-- When an alert was last raised, for the dedup of one hour per rule and tenant (E13 section 6). The platform itself
-- has the tenant id 00000000-0000-0000-0000-000000000000.
CREATE TABLE app.alert_state
(
    alert_rule    varchar(40)      NOT NULL,
    tenant_id     uniqueidentifier NOT NULL,
    firing_since  datetime2(3)     NOT NULL,
    last_sent_at  datetime2(3)     NOT NULL,
    resolved_at   datetime2(3)     NULL,
    CONSTRAINT PK_alert_state PRIMARY KEY (alert_rule, tenant_id)
);
GO
