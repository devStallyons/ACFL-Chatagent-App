package com.colorfly.chat.core;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertNull;

import org.junit.Test;

public class FormatTest {

    private static Format.Column column(String format) {
        return new Format.Column("Sales", "", format, null, null, null, null);
    }

    @Test
    public void groupsDigitsTheIndianWay() {
        assertEquals("0", Format.number(0, 0));
        assertEquals("999", Format.number(999, 0));
        assertEquals("1,000", Format.number(1000, 0));
        assertEquals("1,00,000", Format.number(100000, 0));
        assertEquals("12,34,56,789", Format.number(123456789, 0));
        assertEquals("-12,345.50", Format.number(-12345.5, 2));
    }

    @Test
    public void roundsHalfAwayFromZero() {
        assertEquals("3", Format.number(2.5, 0));
        assertEquals("1.25", Format.number(1.245, 2));
    }

    @Test
    public void formatsDatesAndMonths() {
        assertEquals("09-Dec-2026", Format.date("2026-12-09"));
        assertEquals("Nov 2026", Format.month("2026-11"));
        assertEquals("not a date", Format.date("not a date"));
    }

    @Test
    public void showsDateTimesInIst() {
        assertEquals("09-Dec-2026 15:30 IST", Format.dateTime("2026-12-09T10:00:00Z"));
        assertEquals("10-Dec-2026 00:15 IST", Format.dateTime("2026-12-09T18:45:10.123Z"));
        assertEquals("09-Dec-2026 10:00 IST", Format.dateTime("2026-12-09T10:00:00+05:30"));
        assertEquals("09-Dec-2026 15:30 IST", Format.dateTime("2026-12-09T10:00:00"));
        assertEquals("01-Jan-2027 05:29 IST", Format.dateTime("2026-12-31T23:59-0000"));
        assertEquals("soon", Format.dateTime("soon"));
    }

    @Test
    public void formatsMoneyInItsScale() {
        Format.Column crore = new Format.Column("Sales", "", "currency_inr", null, null, "Cr", "measure");
        assertEquals("12.35", Format.value(123456789.0, crore));
        Format.Column lakh = new Format.Column("Sales", "", "currency_inr", null, null, "lakh", null);
        assertEquals("1.50", Format.value(150000.0, lakh));
        assertEquals("1,50,000", Format.value(150000.0, column("currency_inr")));
    }

    @Test
    public void formatsOtherValues() {
        assertEquals("-", Format.value(null, column("integer")));
        assertEquals("Yes", Format.value(true, column("")));
        assertEquals("12.5%", Format.value(0.125, column("percent")));
        assertEquals("1,234.50", Format.value(1234.5, column("decimal")));
        assertEquals("1,235", Format.value(1234.5, column("integer")));
        assertEquals("09-Dec-2026", Format.value("2026-12-09", column("date")));
        assertEquals("Delhi", Format.value("Delhi", column("")));
    }

    @Test
    public void namesTheUnitForAHeader() {
        assertEquals("₹ Cr", Format.unitOf(new Format.Column("Sales", "", "currency_inr", null, null, "Cr", "measure")));
        assertNull(Format.unitOf(new Format.Column("Qty", "", "integer", null, "pcs", null, "measure")));
        assertEquals("pcs", Format.unitOf(new Format.Column("Qty", "", "integer", null, "pcs", null, "dimension")));
        assertNull(Format.unitOf(new Format.Column("Sales ₹", "", "currency_inr", null, null, null, null)));
    }

    @Test
    public void formatsBytes() {
        assertEquals("512 B", Format.bytes(512));
        assertEquals("1.5 KB", Format.bytes(1536));
        assertEquals("2.0 MB", Format.bytes(2 * 1024 * 1024));
    }

    @Test
    public void splitsTheInterpretationIntoItsParts() {
        assertEquals(java.util.List.of("Activation value from 01-Nov-2026 to 30-Nov-2026", "scope: SH area", "Defined metric"),
                Format.parts("Activation value from 01-Nov-2026 to 30-Nov-2026 · scope: SH area ·  Defined metric "));
        assertEquals(java.util.List.of("Net sales in November"), Format.parts("Net sales in November"));
        assertEquals(java.util.List.of(), Format.parts("  "));
        // A middle dot without spaces belongs to the text.
        assertEquals(java.util.List.of("A·B", "C"), Format.parts("A·B · C"));
    }

    @Test
    public void breaksALongHeadingAtTheSpaceNearestItsMiddle() {
        assertEquals("Activation\nvalue (₹ Cr)", Format.twoLines("Activation value (₹ Cr)"));
        assertEquals("Activation\nunits", Format.twoLines("Activation units"));
        assertEquals("Total net\nsales value", Format.twoLines("Total net sales value"));
        // Short headings and single words stay on one line.
        assertEquals("Dealer", Format.twoLines("Dealer"));
        assertEquals("Units sold", Format.twoLines("Units sold"));
        assertEquals("Secondarysalesvalue", Format.twoLines("Secondarysalesvalue"));
        assertEquals("", Format.twoLines(""));
    }
}
