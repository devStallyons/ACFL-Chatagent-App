package com.colorfly.chat;

import static org.junit.Assert.assertThrows;

import java.util.Map;
import org.junit.Test;

public class ConfigTest {

    private final ColorflyChat.Auth auth = Map::of;

    @Test
    public void acceptsHttps() {
        new ColorflyChat.Config("https://api.example.com/colorfly", auth);
    }

    @Test
    public void acceptsPlainHttpOnlyOnThisDevice() {
        // A phone on USB reaches the developer's PC through adb reverse as localhost.
        new ColorflyChat.Config("http://localhost:8300/relay", auth);
        new ColorflyChat.Config("http://127.0.0.1:8300/relay", auth);
        assertThrows(IllegalArgumentException.class, () -> new ColorflyChat.Config("http://api.example.com/colorfly", auth));
        assertThrows(IllegalArgumentException.class, () -> new ColorflyChat.Config("http://localhost.example.com/x", auth));
        assertThrows(IllegalArgumentException.class, () -> new ColorflyChat.Config("http://localhost@evil.example/x", auth));
    }
}
