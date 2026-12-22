package com.colorfly.chat.core;

import static org.junit.Assert.assertEquals;

import java.util.ArrayList;
import java.util.List;
import org.junit.Test;

public class SseParserTest {

    private final List<String> seen = new ArrayList<>();
    private final SseParser parser = new SseParser(seen::add);

    @Test
    public void emitsTheDataOfEachFrame() {
        parser.feed("data: {\"type\":\"RUN_STARTED\"}\n\ndata: {\"type\":\"RUN_FINISHED\"}\n\n");
        assertEquals(List.of("{\"type\":\"RUN_STARTED\"}", "{\"type\":\"RUN_FINISHED\"}"), seen);
    }

    @Test
    public void joinsAFrameThatArrivesInPieces() {
        parser.feed("da");
        parser.feed("ta: {\"a\"");
        parser.feed(":1}\n");
        assertEquals(List.of(), seen);
        parser.feed("\n");
        assertEquals(List.of("{\"a\":1}"), seen);
    }

    @Test
    public void joinsSeveralDataLinesWithNewLines() {
        parser.feed("data: one\ndata: two\n\n");
        assertEquals(List.of("one\ntwo"), seen);
    }

    @Test
    public void skipsCommentsAndOtherFields() {
        parser.feed(": heartbeat\n\nevent: x\nid: 7\ndata: y\n\n");
        assertEquals(List.of("y"), seen);
    }

    @Test
    public void acceptsCarriageReturnLineEnds() {
        parser.feed("data: a\r\n\r\ndata: b\r\r");
        assertEquals(List.of("a", "b"), seen);
    }

    @Test
    public void keepsTheSpaceAfterTheFirstOne() {
        parser.feed("data:  x\n\ndata:y\n\n");
        assertEquals(List.of(" x", "y"), seen);
    }

    @Test
    public void finishEmitsAnUnterminatedLastFrame() {
        parser.feed("data: last");
        parser.finish();
        assertEquals(List.of("last"), seen);
    }
}
