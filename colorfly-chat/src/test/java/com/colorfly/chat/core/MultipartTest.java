package com.colorfly.chat.core;

import static org.junit.Assert.assertArrayEquals;
import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertThrows;

import java.nio.charset.StandardCharsets;
import org.junit.Test;

public class MultipartTest {

    @Test
    public void writesFieldsAndTheFileInOrder() {
        Multipart form = new Multipart("BOUNDARY");
        form.field("languageHint", "auto");
        form.file("audio", "question.m4a", "audio/mp4", "abc".getBytes(StandardCharsets.UTF_8));

        assertEquals("multipart/form-data; boundary=BOUNDARY", form.contentType());
        assertEquals("--BOUNDARY\r\n"
                + "Content-Disposition: form-data; name=\"languageHint\"\r\n\r\n"
                + "auto\r\n"
                + "--BOUNDARY\r\n"
                + "Content-Disposition: form-data; name=\"audio\"; filename=\"question.m4a\"\r\n"
                + "Content-Type: audio/mp4\r\n\r\n"
                + "abc\r\n"
                + "--BOUNDARY--\r\n", new String(form.finish(), StandardCharsets.UTF_8));
    }

    @Test
    public void keepsTheFileBytesExactly() {
        byte[] audio = {0, (byte) 0xFF, 13, 10, (byte) 0x80};
        Multipart form = new Multipart("B");
        form.file("audio", "a.m4a", "audio/mp4", audio);
        byte[] body = form.finish();

        String head = "--B\r\nContent-Disposition: form-data; name=\"audio\"; filename=\"a.m4a\"\r\nContent-Type: audio/mp4\r\n\r\n";
        byte[] inBody = new byte[audio.length];
        System.arraycopy(body, head.length(), inBody, 0, audio.length);
        assertArrayEquals(audio, inBody);
    }

    @Test
    public void refusesValuesThatWouldBreakTheForm() {
        Multipart form = new Multipart("B");
        assertThrows(IllegalArgumentException.class, () -> form.field("threadId", "x\r\n--B"));
        assertThrows(IllegalArgumentException.class, () -> form.file("audio", "a\".m4a", "audio/mp4", new byte[0]));
    }

    @Test
    public void makesADifferentBoundaryEachTime() {
        String first = new Multipart().contentType();
        String second = new Multipart().contentType();
        assertEquals(false, first.equals(second));
    }
}
