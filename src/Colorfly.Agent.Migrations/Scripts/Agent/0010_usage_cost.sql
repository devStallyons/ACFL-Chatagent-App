-- What the model calls cost (E13 section 6). Amounts are in USD. A usage day is a
-- calendar day in India (UTC+5:30), a month a calendar month there (BR-AUD-E13-14).
--
-- The service adds the rows of its setting Cost:Prices. A row never changes: the
-- calls refer to it. A new price is a new row with a later effective_from, an
-- India date (DR-0198).
CREATE TABLE app.price
(
    price_id             int IDENTITY   NOT NULL CONSTRAINT PK_price PRIMARY KEY,
    model_id             varchar(32)    NOT NULL,
    route                varchar(12)    NOT NULL CONSTRAINT CK_price_route CHECK (route IN ('claude_api', 'bedrock')),
    effective_from       date           NOT NULL,
    input_per_mtok       decimal(10, 4) NOT NULL CONSTRAINT CK_price_input CHECK (input_per_mtok >= 0),
    cache_write_per_mtok decimal(10, 4) NOT NULL CONSTRAINT CK_price_cache_write CHECK (cache_write_per_mtok >= 0),
    cache_read_per_mtok  decimal(10, 4) NOT NULL CONSTRAINT CK_price_cache_read CHECK (cache_read_per_mtok >= 0),
    output_per_mtok      decimal(10, 4) NOT NULL CONSTRAINT CK_price_output CHECK (output_per_mtok >= 0),
    regional_premium     decimal(5, 4)  NOT NULL CONSTRAINT CK_price_premium CHECK (regional_premium BETWEEN 0 AND 0.5),
    currency             char(3)        NOT NULL CONSTRAINT DF_price_currency DEFAULT 'USD' CONSTRAINT CK_price_currency CHECK (currency = 'USD'),
    source_ref           nvarchar(200)  NOT NULL,
    CONSTRAINT UQ_price UNIQUE (model_id, route, effective_from)
);
GO

-- Null until a price is known; the service fills in the older calls when it starts.
ALTER TABLE app.llm_call ADD
    cost_usd decimal(12, 6) NULL,
    price_id int            NULL CONSTRAINT FK_llm_call_price REFERENCES app.price (price_id);
GO

-- For the number of runs of a day.
CREATE INDEX IX_run_tenant ON app.run (tenant_id, started_at) INCLUDE (status);
GO

-- The sum of app.llm_call and the number of ended runs per tenant and usage day. A
-- call belongs to the day it started on, a run as well.
CREATE TABLE app.usage_daily
(
    tenant_id          uniqueidentifier NOT NULL,
    usage_date         date             NOT NULL,
    runs               int              NOT NULL,
    scheduled_runs     int              NOT NULL CONSTRAINT DF_usage_daily_scheduled DEFAULT 0,
    llm_calls          int              NOT NULL,
    tokens_in          bigint           NOT NULL,
    tokens_cache_read  bigint           NOT NULL,
    tokens_cache_write bigint           NOT NULL,
    tokens_out         bigint           NOT NULL,
    cost_usd           decimal(14, 6)   NOT NULL,
    updated_at         datetime2(3)     NOT NULL,
    CONSTRAINT PK_usage_daily PRIMARY KEY (tenant_id, usage_date)
);
GO

-- When a tenant first reached 80 % and 100 % of its budget in a month (yyyy-MM), so
-- that each is reported once. Whether it is blocked follows from spend and budget.
CREATE TABLE app.budget_state
(
    tenant_id   uniqueidentifier NOT NULL,
    month       char(7)          NOT NULL,
    warned80_at datetime2(3)     NULL,
    blocked_at  datetime2(3)     NULL,
    CONSTRAINT PK_budget_state PRIMARY KEY (tenant_id, month)
);
GO
