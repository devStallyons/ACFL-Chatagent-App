-- The thumbs-down review queue, promotions and the approved example store for Tier 3
-- (E14 sections 3.7 and 6, E06 sections 3.7 and 6). Times are UTC.

-- The review of a feedback row (E14 feedback: cause, review_note, reviewed_by, reviewed_at).
-- review_status 'New' is the status Open of the admin API.
ALTER TABLE app.feedback ADD
    review_note nvarchar(2000) NULL,
    reviewed_at datetime2(3)   NULL;
GO

-- A question with corrected SQL (target example) or a reference (target golden), promoted from a
-- feedback row. Pending until it is exported as YAML for a pull request, Exported until a published
-- catalogue version (examples) holds it, then Applied with that version.
CREATE TABLE app.promotion
(
    promotion_id    uniqueidentifier NOT NULL CONSTRAINT PK_promotion PRIMARY KEY,
    feedback_id     uniqueidentifier NOT NULL CONSTRAINT FK_promotion_feedback REFERENCES app.feedback (feedback_id),
    target          varchar(8)       NOT NULL CONSTRAINT CK_promotion_target CHECK (target IN ('example', 'golden')),
    payload_json    nvarchar(max)    NOT NULL CONSTRAINT CK_promotion_payload CHECK (ISJSON(payload_json) = 1),
    status          varchar(10)      NOT NULL CONSTRAINT CK_promotion_status CHECK (status IN ('Pending', 'Exported', 'Applied')),
    created_by      nvarchar(100)    NOT NULL,
    created_at      datetime2(3)     NOT NULL,
    exported_by     nvarchar(100)    NULL,
    exported_at     datetime2(3)     NULL,
    applied_version varchar(64)      NULL,
    applied_at      datetime2(3)     NULL
);

CREATE INDEX IX_promotion_status ON app.promotion (status, target, created_at);
CREATE INDEX IX_promotion_feedback ON app.promotion (feedback_id);
GO

-- Approved question and SQL pairs for the Tier 3 context (FR-CAT-011). Generic SQL on the ai views,
-- not tenant data. example_key is the id of the example in examples/*.yaml of a catalogue bundle;
-- null for an example added through the admin API. store_version grows with every change of the store.
CREATE TABLE app.approved_example
(
    example_id     uniqueidentifier NOT NULL CONSTRAINT PK_approved_example PRIMARY KEY,
    example_key    varchar(64)      NULL,
    question       nvarchar(500)    NOT NULL,
    language       varchar(8)       NOT NULL CONSTRAINT CK_approved_example_language CHECK (language IN ('en', 'hi', 'hinglish')),
    sql_text       nvarchar(max)    NOT NULL,
    tags_json      nvarchar(1000)   NOT NULL CONSTRAINT CK_approved_example_tags CHECK (ISJSON(tags_json) = 1),
    objects_json   nvarchar(1000)   NOT NULL CONSTRAINT CK_approved_example_objects CHECK (ISJSON(objects_json) = 1),
    store_version  int              NOT NULL,
    status         varchar(10)      NOT NULL CONSTRAINT CK_approved_example_status CHECK (status IN ('active', 'retired')),
    source         varchar(10)      NOT NULL CONSTRAINT CK_approved_example_source CHECK (source IN ('seed', 'review')),
    approved_by    nvarchar(100)    NOT NULL,
    approved_at    datetime2(3)     NOT NULL,
    source_run_id  nvarchar(64)     COLLATE Latin1_General_100_BIN2 NULL,
    promotion_id   uniqueidentifier NULL,
    retired_reason nvarchar(400)    NULL,
    retired_at     datetime2(3)     NULL
);

CREATE UNIQUE INDEX UX_approved_example_key ON app.approved_example (example_key) WHERE example_key IS NOT NULL;
CREATE INDEX IX_approved_example_status ON app.approved_example (status, store_version);
GO
