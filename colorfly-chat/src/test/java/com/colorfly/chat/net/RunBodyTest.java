package com.colorfly.chat.net;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;

import org.json.JSONObject;
import org.junit.Test;

public class RunBodyTest {

    private static JSONObject colorfly(AgentClient.Question question) {
        return AgentClient.runBody(question).optJSONObject("forwardedProps").optJSONObject("colorfly");
    }

    @Test
    public void typedQuestionIsText() {
        JSONObject colorfly = colorfly(new AgentClient.Question("thread-123", "run-12345", "sales today", null, null, null));
        assertEquals("text", colorfly.optString("inputMode"));
        assertFalse(colorfly.has("transcriptionId"));
        assertFalse(colorfly.has("clarification"));
    }

    @Test
    public void spokenQuestionIsVoiceWithItsTranscript() {
        JSONObject colorfly = colorfly(new AgentClient.Question("thread-123", "run-12345", "sales today", null, null, "tr-1234567"));
        assertEquals("voice", colorfly.optString("inputMode"));
        assertEquals("tr-1234567", colorfly.optString("transcriptionId"));
    }

    @Test
    public void sendsOnlyTheNewMessage() {
        JSONObject body = AgentClient.runBody(new AgentClient.Question("thread-123", "run-12345", "sales today", "cl-1", "o1", null));
        assertEquals("thread-123", body.optString("threadId"));
        assertEquals("run-12345", body.optString("runId"));
        assertEquals(1, body.optJSONArray("messages").length());
        assertEquals("user", body.optJSONArray("messages").optJSONObject(0).optString("role"));
        assertEquals("sales today", body.optJSONArray("messages").optJSONObject(0).optString("content"));
        JSONObject clarification = body.optJSONObject("forwardedProps").optJSONObject("colorfly").optJSONObject("clarification");
        assertEquals("cl-1", clarification.optString("clarificationId"));
        assertEquals("o1", clarification.optString("optionId"));
    }
}
