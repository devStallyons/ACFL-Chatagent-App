-- Voice input (E12 section 6). Metadata of each transcription only: no audio and no transcript text, just
-- the length and the SHA-256 of the text (BR-VOX-E12-05, NFR-PRIV-004). Kept 365 days as usage evidence.

CREATE TABLE app.voice_transcription
(
    transcription_id  uniqueidentifier NOT NULL CONSTRAINT PK_voice_transcription PRIMARY KEY NONCLUSTERED,
    tenant_id         uniqueidentifier NOT NULL,
    user_id           nvarchar(128)  COLLATE Latin1_General_100_BIN2 NOT NULL,
    thread_id         nvarchar(64)   COLLATE Latin1_General_100_BIN2 NULL,
    provider          varchar(16)    NOT NULL,
    model             nvarchar(64)   NULL,
    format            varchar(8)     NULL,
    size_bytes        int            NOT NULL,
    duration_ms       int            NULL,
    language          varchar(8)     NULL,
    code_mix          bit            NOT NULL CONSTRAINT DF_voice_transcription_code_mix DEFAULT 0,
    confidence        decimal(4, 3)  NULL,
    text_length       int            NULL,
    text_sha256       binary(32)     NULL,
    vendor_latency_ms int            NULL,
    total_latency_ms  int            NOT NULL,
    status            varchar(16)    NOT NULL CONSTRAINT CK_voice_transcription_status CHECK (status IN ('Ok', 'Empty', 'Rejected', 'Failed')),
    error_code        varchar(32)    NULL,
    created_at        datetime2(3)   NOT NULL
);

-- Usage per tenant and day; the purge goes by age.
CREATE CLUSTERED INDEX IX_voice_transcription_tenant ON app.voice_transcription (tenant_id, created_at);
CREATE INDEX IX_voice_transcription_created ON app.voice_transcription (created_at);
GO

-- Vocabulary hints per tenant (UC-VOX-03): product, store, city and dealer names only, never customer data
-- (BR-VOX-E12-10). The latest 3 versions are kept.
CREATE TABLE app.voice_vocabulary
(
    tenant_id  uniqueidentifier NOT NULL,
    version    int              NOT NULL,
    terms_json nvarchar(max)    NOT NULL CONSTRAINT CK_voice_vocabulary_terms CHECK (ISJSON(terms_json) = 1),
    term_count int              NOT NULL,
    sha256     binary(32)       NOT NULL,
    built_at   datetime2(3)     NOT NULL,
    CONSTRAINT PK_voice_vocabulary PRIMARY KEY (tenant_id, version)
);
GO

-- Speech-to-text per tenant and usage day, for the allocation of voice cost [DR-0062]: transcriptions that
-- reached the vendor, and the seconds of audio of those that returned a transcript.
ALTER TABLE app.usage_daily ADD
    stt_requests int NOT NULL CONSTRAINT DF_usage_daily_stt_requests DEFAULT 0,
    stt_seconds  int NOT NULL CONSTRAINT DF_usage_daily_stt_seconds DEFAULT 0;
GO
