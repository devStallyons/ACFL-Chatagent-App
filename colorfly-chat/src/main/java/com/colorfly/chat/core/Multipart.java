package com.colorfly.chat.core;

import java.io.ByteArrayOutputStream;
import java.nio.charset.StandardCharsets;
import java.util.UUID;

/** A multipart/form-data body, built in memory: used for a voice clip, which is at most 2 MB. */
public final class Multipart {

    private final String boundary;
    private final ByteArrayOutputStream body = new ByteArrayOutputStream();

    public Multipart() {
        this("colorfly-" + UUID.randomUUID());
    }

    public Multipart(String boundary) {
        this.boundary = boundary;
    }

    public String contentType() {
        return "multipart/form-data; boundary=" + boundary;
    }

    public Multipart field(String name, String value) {
        write("--" + boundary + "\r\nContent-Disposition: form-data; name=\"" + plain(name) + "\"\r\n\r\n" + plain(value) + "\r\n");
        return this;
    }

    public Multipart file(String name, String fileName, String contentType, byte[] content) {
        write("--" + boundary + "\r\nContent-Disposition: form-data; name=\"" + plain(name) + "\"; filename=\""
                + plain(fileName) + "\"\r\nContent-Type: " + plain(contentType) + "\r\n\r\n");
        body.write(content, 0, content.length);
        write("\r\n");
        return this;
    }

    public byte[] finish() {
        write("--" + boundary + "--\r\n");
        return body.toByteArray();
    }

    private void write(String text) {
        byte[] bytes = text.getBytes(StandardCharsets.UTF_8);
        body.write(bytes, 0, bytes.length);
    }

    /** Names and values here are the widget's own; a line break or quote in one would break the form. */
    private static String plain(String value) {
        if (value.indexOf('\r') >= 0 || value.indexOf('\n') >= 0 || value.indexOf('"') >= 0) {
            throw new IllegalArgumentException("not allowed in a form field: " + value);
        }
        return value;
    }
}
