package com.colorfly.chat.core;

import org.json.JSONObject;

/** The agent's text for a spoken question. It starts no run: the text goes into the input box for the user to send. */
public record Transcript(String transcriptionId, String text, boolean lowConfidence, String message) {

    public static Transcript parse(JSONObject json) {
        String id = string(json, "transcriptionId");
        String message = string(json, "message");
        return new Transcript(id.isEmpty() ? null : id, string(json, "text").trim(),
                json.optBoolean("lowConfidence", false), message.isEmpty() ? null : message);
    }

    // Android's optString gives the text "null" for a JSON null.
    private static String string(JSONObject json, String key) {
        return json.isNull(key) ? "" : json.optString(key, "");
    }

    /** False when the agent heard nothing (silence or noise). */
    public boolean heard() {
        return !text.isEmpty();
    }
}
