package com.colorfly.chat.core;

import java.util.function.Consumer;

/**
 * Reads a server-sent event stream that arrives in pieces. Every frame with data lines gives one payload (the data
 * lines joined with new lines); comments, other fields and frames without data are skipped.
 */
public final class SseParser {

    private final Consumer<String> onData;
    private final StringBuilder line = new StringBuilder();
    private final StringBuilder data = new StringBuilder();
    private boolean hasData;
    private boolean lastWasCarriageReturn;

    public SseParser(Consumer<String> onData) {
        this.onData = onData;
    }

    public void feed(CharSequence chunk) {
        for (int i = 0; i < chunk.length(); i++) {
            char c = chunk.charAt(i);
            if (c == '\n' && lastWasCarriageReturn) {
                lastWasCarriageReturn = false;
                continue; // the second half of \r\n
            }
            lastWasCarriageReturn = c == '\r';
            if (c == '\n' || c == '\r') {
                endLine();
            } else {
                line.append(c);
            }
        }
    }

    /** The stream closed: a last frame without its blank line still counts. */
    public void finish() {
        if (line.length() > 0) {
            endLine();
        }
        dispatch();
    }

    private void endLine() {
        if (line.length() == 0) {
            dispatch();
            return;
        }
        String text = line.toString();
        line.setLength(0);
        if (text.startsWith("data:")) {
            String value = text.substring(5);
            if (value.startsWith(" ")) {
                value = value.substring(1);
            }
            if (hasData) {
                data.append('\n');
            }
            data.append(value);
            hasData = true;
        }
    }

    private void dispatch() {
        if (hasData) {
            String payload = data.toString();
            data.setLength(0);
            hasData = false;
            onData.accept(payload);
        }
    }
}
