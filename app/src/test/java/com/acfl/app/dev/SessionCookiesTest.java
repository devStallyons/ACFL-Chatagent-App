package com.acfl.app.dev;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNull;

import java.util.List;
import org.junit.Test;

public class SessionCookiesTest {

    @Test
    public void keepsTheValuesOfSetCookie() {
        SessionCookies cookies = new SessionCookies("");
        cookies.accept(List.of("colorfly_relay_session=abc; path=/; httponly; samesite=strict", "other=1"));
        assertEquals("colorfly_relay_session=abc; other=1", cookies.header());
    }

    @Test
    public void anExpiredCookieIsRemoved() {
        SessionCookies cookies = new SessionCookies("colorfly_relay_session=abc");
        cookies.accept(List.of("colorfly_relay_session=; expires=Thu, 01 Jan 1970 00:00:00 GMT; path=/"));
        assertNull(cookies.header());
        cookies = new SessionCookies("a=1");
        cookies.accept(List.of("a=2; Max-Age=0"));
        assertNull(cookies.header());
    }

    @Test
    public void savesAndRestores() {
        SessionCookies cookies = new SessionCookies("");
        cookies.accept(List.of("a=1", "b=x=y"));
        assertEquals("a=1; b=x=y", new SessionCookies(cookies.save()).header());
    }

    @Test
    public void clearForgetsAll() {
        SessionCookies cookies = new SessionCookies("a=1");
        cookies.clear();
        assertNull(cookies.header());
        assertEquals("", cookies.save());
    }
}
