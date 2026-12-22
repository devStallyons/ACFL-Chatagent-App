package com.colorfly.chat.core;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertFalse;
import static org.junit.Assert.assertNull;
import static org.junit.Assert.assertTrue;

import org.json.JSONObject;
import org.junit.Test;

public class TranscriptTest {

    private static Transcript parse(String json) {
        try {
            return Transcript.parse(new JSONObject(json));
        } catch (org.json.JSONException e) {
            throw new AssertionError(e);
        }
    }

    @Test
    public void readsTheTextTrimmed() {
        Transcript transcript = parse("{\"transcriptionId\":\"9b1c2d3e-0000-4000-8000-000000000001\",\"text\":\"  aaj ki sales  \","
                + "\"language\":\"hi-IN\",\"codeMix\":true,\"confidence\":0.91,\"lowConfidence\":false,\"durationMs\":2400}");
        assertEquals("9b1c2d3e-0000-4000-8000-000000000001", transcript.transcriptionId());
        assertEquals("aaj ki sales", transcript.text());
        assertTrue(transcript.heard());
        assertFalse(transcript.lowConfidence());
        assertNull(transcript.message());
    }

    @Test
    public void nothingHeardKeepsTheAgentsMessage() {
        Transcript transcript = parse("{\"transcriptionId\":\"t-1\",\"text\":\"\",\"lowConfidence\":false,"
                + "\"message\":\"I couldn't hear anything. Please try again or type.\"}");
        assertFalse(transcript.heard());
        assertEquals("I couldn't hear anything. Please try again or type.", transcript.message());
    }

    @Test
    public void flagsLowConfidence() {
        assertTrue(parse("{\"transcriptionId\":\"t-1\",\"text\":\"sales\",\"lowConfidence\":true}").lowConfidence());
    }

    @Test
    public void jsonNullsAreEmpty() {
        Transcript transcript = parse("{\"transcriptionId\":null,\"text\":null,\"message\":null}");
        assertNull(transcript.transcriptionId());
        assertEquals("", transcript.text());
        assertNull(transcript.message());
    }

    @Test
    public void missingFieldsAreSafe() {
        Transcript transcript = parse("{}");
        assertEquals("", transcript.text());
        assertNull(transcript.transcriptionId());
        assertFalse(transcript.heard());
    }
}
