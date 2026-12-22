-- Golden question sets and their evaluation (E14 section 6). Times are UTC.
--
-- A version never changes: sha256 is the hash of its files. The questions hold all that
-- an evaluation needs, with the text of reference SQL and CSV files in expected_json.
CREATE TABLE app.golden_set_version
(
    set_version   nvarchar(40)  COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT PK_golden_set_version PRIMARY KEY,
    snapshot_id   nvarchar(64)  NOT NULL,
    default_as_of datetimeoffset(0) NOT NULL,
    sha256        char(64)      NOT NULL,
    stats_json    nvarchar(max) NOT NULL CONSTRAINT CK_golden_set_version_stats CHECK (ISJSON(stats_json) = 1),
    imported_by   nvarchar(128) NOT NULL,
    imported_at   datetime2(3)  NOT NULL
);

CREATE TABLE app.golden_question
(
    set_version   nvarchar(40)   COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT FK_golden_question_set REFERENCES app.golden_set_version (set_version),
    question_id   nvarchar(40)   COLLATE Latin1_General_100_BIN2 NOT NULL,
    position      int            NOT NULL,
    chain_id      nvarchar(40)   COLLATE Latin1_General_100_BIN2 NULL,
    step          tinyint        NULL,
    question      nvarchar(2000) NOT NULL,
    language      varchar(10)    NOT NULL CONSTRAINT CK_golden_question_language CHECK (language IN ('en', 'hi', 'hinglish')),
    tags_json     nvarchar(max)  NOT NULL CONSTRAINT CK_golden_question_tags CHECK (ISJSON(tags_json) = 1),
    expected_kind varchar(20)    NOT NULL CONSTRAINT CK_golden_question_kind CHECK (expected_kind IN ('resultSet', 'clarification', 'refusal', 'confirmation')),
    expected_tier tinyint        NULL CONSTRAINT CK_golden_question_tier CHECK (expected_tier BETWEEN 1 AND 3),
    expected_json nvarchar(max)  NOT NULL CONSTRAINT CK_golden_question_expected CHECK (ISJSON(expected_json) = 1),
    role          varchar(16)    NOT NULL,
    user_ref      nvarchar(40)   NOT NULL,
    seed_id       nvarchar(10)   NULL,
    as_of         datetimeoffset(0) NOT NULL,
    tenant_scope  nvarchar(200)  NOT NULL,
    CONSTRAINT PK_golden_question PRIMARY KEY (set_version, question_id),
    CONSTRAINT CK_golden_question_step CHECK ((chain_id IS NULL AND step IS NULL) OR (chain_id IS NOT NULL AND step IS NOT NULL))
);
GO
