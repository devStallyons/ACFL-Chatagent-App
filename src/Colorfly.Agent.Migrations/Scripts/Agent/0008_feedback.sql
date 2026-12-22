-- Thumbs up or down of a user for an answer (E08 section 6). Times are UTC.
-- The comment can hold personal data. review_status is null for a thumb up that was
-- never a thumb down; the review itself comes with the admin API (E14).
CREATE TABLE app.feedback
(
    feedback_id   uniqueidentifier NOT NULL CONSTRAINT PK_feedback PRIMARY KEY,
    tenant_id     uniqueidentifier NOT NULL,
    user_id       nvarchar(128)  COLLATE Latin1_General_100_BIN2 NOT NULL,
    run_id        nvarchar(64)   COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT FK_feedback_run REFERENCES app.run (run_id),
    rating        varchar(4)     NOT NULL CONSTRAINT CK_feedback_rating CHECK (rating IN ('up', 'down')),
    comment       nvarchar(1000) NULL,
    created_at    datetime2(3)   NOT NULL,
    updated_at    datetime2(3)   NOT NULL,
    cause         nvarchar(200)  NULL,
    reviewed_by   nvarchar(128)  NULL,
    review_status varchar(16)    NULL CONSTRAINT CK_feedback_review_status CHECK (review_status IN ('New', 'Reviewed', 'Promoted', 'Dismissed', 'Closed')),
    CONSTRAINT UQ_feedback_run_user UNIQUE (run_id, user_id)
);

-- For the review queue: what nobody has looked at yet.
CREATE INDEX IX_feedback_new ON app.feedback (tenant_id, created_at) WHERE review_status = 'New';
GO
