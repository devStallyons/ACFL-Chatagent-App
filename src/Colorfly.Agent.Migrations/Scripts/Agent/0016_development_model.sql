-- A cheaper model may answer in Development (Agent:Llm:DevelopmentModel). Its calls are
-- recorded under their own name, so that their cost is right and nobody takes them for
-- those of the product. The service itself refuses the setting outside Development.
ALTER TABLE app.llm_call DROP CONSTRAINT CK_llm_call_model;
GO

ALTER TABLE app.llm_call WITH CHECK ADD CONSTRAINT CK_llm_call_model
    CHECK (model_canonical_id IN ('claude-opus-5-5', 'claude-haiku-5-5'));
GO
