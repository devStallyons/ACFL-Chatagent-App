package com.colorfly.chat.core;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import org.json.JSONObject;
import org.junit.Test;

public class AnswerTest {

    private final Answer answer = new Answer("run-12345678");

    private void apply(String json) {
        try {
            answer.apply(new JSONObject(json));
        } catch (org.json.JSONException e) {
            throw new AssertionError(e);
        }
    }

    @Test
    public void streamsTextIntoOneBlockPerMessage() {
        apply("{\"type\":\"TEXT_MESSAGE_START\",\"messageId\":\"m1\"}");
        apply("{\"type\":\"TEXT_MESSAGE_CONTENT\",\"messageId\":\"m1\",\"delta\":\"Sales were \"}");
        apply("{\"type\":\"TEXT_MESSAGE_CONTENT\",\"messageId\":\"m1\",\"delta\":\"up.\"}");
        assertEquals(1, answer.blocks().size());
        assertEquals("Sales were up.", ((Block.Text) answer.blocks().get(0)).text());
    }

    @Test
    public void showsTheStepInPlainWords() {
        apply("{\"type\":\"STEP_STARTED\",\"stepName\":\"querying\"}");
        assertEquals("Fetching the figures", answer.step());
        apply("{\"type\":\"STEP_STARTED\",\"stepName\":\"check_scope\"}");
        assertEquals("Check scope", answer.step());
        apply("{\"type\":\"STEP_FINISHED\"}");
        assertNull(answer.step());
    }

    @Test
    public void finishesAndIgnoresLaterEvents() {
        apply("{\"type\":\"RUN_FINISHED\"}");
        assertFalse(answer.streaming());
        assertTrue(answer.finished());
        apply("{\"type\":\"TEXT_MESSAGE_START\",\"messageId\":\"m1\"}");
        assertEquals(0, answer.blocks().size());
    }

    @Test
    public void anErrorEndsTheAnswerWithItsMessage() {
        apply("{\"type\":\"RUN_ERROR\",\"code\":\"X\",\"message\":\"Too many questions.\"}");
        assertFalse(answer.streaming());
        assertEquals("Too many questions.", ((Block.Error) answer.blocks().get(0)).text());
    }

    @Test
    public void oneRowOfMeasuresBecomesFigures() {
        apply("{\"type\":\"CUSTOM\",\"name\":\"colorfly.table\",\"value\":{"
                + "\"columns\":[{\"name\":\"sales\",\"label\":\"Sales\",\"type\":\"decimal\",\"format\":\"currency_inr\",\"displayScale\":\"Cr\",\"role\":\"measure\"}],"
                + "\"rows\":[[123456789]]}}");
        Block.Figures figures = (Block.Figures) answer.blocks().get(0);
        assertEquals("Sales (₹ Cr)", figures.items().get(0).label());
        assertEquals("12.35", figures.items().get(0).value());
    }

    @Test
    public void manyRowsBecomeATableWithACountNote() {
        apply("{\"type\":\"CUSTOM\",\"name\":\"colorfly.table\",\"value\":{\"title\":\"By state\","
                + "\"columns\":[{\"label\":\"State\",\"type\":\"string\",\"format\":\"\"},{\"label\":\"Qty\",\"type\":\"integer\",\"format\":\"integer\",\"role\":\"measure\"}],"
                + "\"rows\":[[\"Delhi\",1200],[\"Goa\",null]],\"totalRows\":40}}");
        Block.Table table = (Block.Table) answer.blocks().get(0);
        assertEquals("By state", table.caption());
        assertEquals("Qty", table.columns().get(1));
        assertTrue(table.numeric()[1]);
        assertFalse(table.numeric()[0]);
        assertEquals("1,200", table.rows().get(0).get(1));
        assertEquals("-", table.rows().get(1).get(1));
        assertEquals("Showing 2 of 40 rows.", ((Block.Note) answer.blocks().get(1)).text());
    }

    @Test
    public void aChartBecomesBarsScaledToTheLargest() {
        apply("{\"type\":\"CUSTOM\",\"name\":\"colorfly.chart\",\"value\":{\"title\":\"Monthly sales\",\"altText\":\"alt\","
                + "\"x\":{\"type\":\"month\",\"values\":[\"2026-10\",\"2026-11\"]},"
                + "\"y\":[{\"field\":\"sales\",\"label\":\"Sales\",\"format\":\"integer\"}],"
                + "\"series\":[{\"label\":\"Sales\",\"yField\":\"sales\",\"data\":[50,200]}]}}");
        Block.Bars bars = (Block.Bars) answer.blocks().get(0);
        assertEquals("Monthly sales", bars.caption());
        assertEquals("Oct 2026", bars.items().get(0).label());
        assertEquals("50", bars.items().get(0).value());
        assertEquals(25.0, bars.items().get(0).share(), 0.001);
        assertEquals(100.0, bars.items().get(1).share(), 0.001);
    }

    @Test
    public void readsInterpretationNoticeAndClarification() {
        apply("{\"type\":\"CUSTOM\",\"name\":\"colorfly.interpretation\",\"value\":{\"text\":\"Sales in Nov\","
                + "\"dataAsOf\":[{\"asOf\":\"2026-12-01\"},{\"asOf\":\"2026-12-09\"}]}}");
        apply("{\"type\":\"CUSTOM\",\"name\":\"colorfly.notice\",\"value\":{\"level\":\"warning\",\"text\":\"Partial data\"}}");
        apply("{\"type\":\"CUSTOM\",\"name\":\"colorfly.clarification\",\"value\":{\"clarificationId\":\"c1\","
                + "\"question\":\"Which year?\",\"options\":[{\"id\":\"o1\",\"label\":\"2026\"},{\"id\":\"\",\"label\":\"bad\"}],\"allowFreeText\":true}}");

        Block.Interpretation interpretation = (Block.Interpretation) answer.blocks().get(0);
        assertEquals("Sales in Nov", interpretation.text());
        assertEquals("2026-12-09", interpretation.asOf());
        assertTrue(((Block.Note) answer.blocks().get(1)).warning());
        Block.Clarification clarification = (Block.Clarification) answer.blocks().get(2);
        assertEquals(1, clarification.options().size());
        assertEquals("2026", clarification.options().get(0).label());
        assertTrue(clarification.allowFreeText());
    }

    @Test
    public void readsFilesAndConfirmations() {
        apply("{\"type\":\"CUSTOM\",\"name\":\"colorfly.file\",\"value\":{\"fileId\":\"f1\",\"fileName\":\"sales.xlsx\","
                + "\"format\":\"xlsx\",\"sizeBytes\":1536,\"rowCount\":1200}}");
        apply("{\"type\":\"CUSTOM\",\"name\":\"colorfly.confirmation\",\"value\":{\"confirmationId\":\"cf_01ARZ3NDEKTSV4RRFFQ69G5FAV\","
                + "\"summary\":\"Send the report\",\"expiresAt\":\"2026-12-22T10:00:00Z\","
                + "\"details\":{\"channel\":\"whatsapp\",\"recipientMasked\":\"+91 ****12\",\"format\":\"pdf\"}}}");

        Block.File file = (Block.File) answer.blocks().get(0);
        assertEquals("XLSX · 1.5 KB · 1,200 rows", file.detail());
        Block.Confirmation confirmation = (Block.Confirmation) answer.blocks().get(1);
        assertEquals("WhatsApp", confirmation.channel());
        assertEquals("PDF", confirmation.detail());
    }

    @Test
    public void skipsUnknownAndMalformedEvents() {
        apply("{\"type\":\"CUSTOM\",\"name\":\"colorfly.runStats\",\"value\":{}}");
        apply("{\"type\":\"CUSTOM\",\"name\":\"colorfly.table\",\"value\":\"nope\"}");
        apply("{\"type\":\"CUSTOM\",\"name\":\"colorfly.confirmation\",\"value\":{\"confirmationId\":\"bad\",\"summary\":\"x\",\"expiresAt\":\"y\"}}");
        apply("{\"type\":\"SOMETHING_NEW\"}");
        assertEquals(0, answer.blocks().size());
        assertTrue(answer.streaming());
    }

    @Test
    public void plainTextJoinsTheBlocksForCopying() {
        apply("{\"type\":\"CUSTOM\",\"name\":\"colorfly.interpretation\",\"value\":{\"text\":\"Sales in Nov\"}}");
        apply("{\"type\":\"TEXT_MESSAGE_START\",\"messageId\":\"m1\"}");
        apply("{\"type\":\"TEXT_MESSAGE_CONTENT\",\"messageId\":\"m1\",\"delta\":\"Up 4%.\"}");
        apply("{\"type\":\"CUSTOM\",\"name\":\"colorfly.table\",\"value\":{"
                + "\"columns\":[{\"label\":\"State\",\"format\":\"\"},{\"label\":\"Qty\",\"format\":\"integer\"}],"
                + "\"rows\":[[\"Goa\",1200],[\"Delhi\",5]]}}");
        apply("{\"type\":\"CUSTOM\",\"name\":\"colorfly.chart\",\"value\":{\"title\":\"Trend\","
                + "\"x\":{\"type\":\"category\",\"values\":[\"A\"]},\"y\":[{\"field\":\"v\",\"format\":\"integer\"}],"
                + "\"series\":[{\"yField\":\"v\",\"data\":[7]}]}}");
        assertEquals("Sales in Nov\n\nUp 4%.\n\nState\tQty\nGoa\t1,200\nDelhi\t5\n\nTrend\nA: 7", answer.plainText());
    }

    @Test
    public void failShowsARefusalAsAnErrorOnce() {
        answer.fail("Too many questions.");
        answer.fail("again");
        assertFalse(answer.streaming());
        assertEquals(1, answer.blocks().size());
        assertEquals("Too many questions.", ((Block.Error) answer.blocks().get(0)).text());
    }

    @Test
    public void endExplainsAStreamThatStoppedEarly() {
        answer.end("The connection was lost.");
        assertFalse(answer.streaming());
        assertEquals("The connection was lost.", ((Block.Note) answer.blocks().get(0)).text());
    }
}
