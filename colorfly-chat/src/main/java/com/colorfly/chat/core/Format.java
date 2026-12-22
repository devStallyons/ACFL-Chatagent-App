package com.colorfly.chat.core;

import java.math.BigDecimal;
import java.math.RoundingMode;
import java.util.Calendar;
import java.util.TimeZone;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/**
 * The display rules of the Colorfly answers (as in the web chat client): Indian digit grouping, one scale per money
 * column, dates as 09-Dec-2026 and times in IST.
 */
public final class Format {

    /** The column fields that decide how a value is shown (colorfly.table and colorfly.chart). */
    public record Column(String label, String type, String format, Integer decimals, String unit, String displayScale, String role) {
    }

    private static final String[] MONTHS = {"Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"};
    private static final Pattern DATE = Pattern.compile("^(\\d{4})-(\\d{2})-(\\d{2})");
    private static final Pattern MONTH = Pattern.compile("^(\\d{4})-(\\d{2})$");
    private static final Pattern DATE_TIME = Pattern.compile(
            "^(\\d{4})-(\\d{2})-(\\d{2})T(\\d{2}):(\\d{2})(?::(\\d{2})(?:\\.\\d+)?)?(Z|[+-]\\d{2}:?\\d{2})?$");
    private static final TimeZone UTC = TimeZone.getTimeZone("UTC");
    private static final TimeZone IST = TimeZone.getTimeZone("Asia/Kolkata");

    private Format() {
    }

    /** 12345678.5 with 2 decimals becomes 1,23,45,678.50. Halves round away from zero. */
    public static String number(double value, int decimals) {
        BigDecimal rounded = BigDecimal.valueOf(value).setScale(decimals, RoundingMode.HALF_UP);
        boolean negative = rounded.signum() < 0;
        String plain = rounded.abs().toPlainString();
        int dot = plain.indexOf('.');
        String whole = dot < 0 ? plain : plain.substring(0, dot);
        String fraction = dot < 0 ? "" : plain.substring(dot);
        return (negative ? "-" : "") + groupIndian(whole) + fraction;
    }

    private static String groupIndian(String digits) {
        if (digits.length() <= 3) {
            return digits;
        }
        String last = digits.substring(digits.length() - 3);
        String rest = digits.substring(0, digits.length() - 3);
        StringBuilder out = new StringBuilder();
        int first = rest.length() % 2;
        if (first > 0) {
            out.append(rest, 0, first);
        }
        for (int i = first; i < rest.length(); i += 2) {
            if (out.length() > 0) {
                out.append(',');
            }
            out.append(rest, i, i + 2);
        }
        return out.append(',').append(last).toString();
    }

    /** 2026-12-09 becomes 09-Dec-2026; anything else stays as it is. */
    public static String date(String value) {
        Matcher m = DATE.matcher(value);
        if (!m.find()) {
            return value;
        }
        int month = Integer.parseInt(m.group(2));
        return month >= 1 && month <= 12 ? m.group(3) + "-" + MONTHS[month - 1] + "-" + m.group(1) : value;
    }

    /** 2026-11 becomes Nov 2026. */
    public static String month(String value) {
        Matcher m = MONTH.matcher(value);
        if (!m.find()) {
            return value;
        }
        int month = Integer.parseInt(m.group(2));
        return month >= 1 && month <= 12 ? MONTHS[month - 1] + " " + m.group(1) : value;
    }

    /**
     * An ISO time becomes 09-Dec-2026 15:30 IST. A time without an offset is read as UTC. Plain java.util, so the
     * host app needs no java.time desugaring on Android 7.
     */
    public static String dateTime(String value) {
        Matcher m = DATE_TIME.matcher(value);
        if (!m.find()) {
            return value;
        }
        Calendar utc = Calendar.getInstance(UTC);
        utc.clear();
        utc.set(Integer.parseInt(m.group(1)), Integer.parseInt(m.group(2)) - 1, Integer.parseInt(m.group(3)),
                Integer.parseInt(m.group(4)), Integer.parseInt(m.group(5)), m.group(6) == null ? 0 : Integer.parseInt(m.group(6)));
        long millis = utc.getTimeInMillis();
        String offset = m.group(7);
        if (offset != null && !offset.equals("Z")) {
            String digits = offset.substring(1).replace(":", "");
            long minutes = Integer.parseInt(digits.substring(0, 2)) * 60L + Integer.parseInt(digits.substring(2, 4));
            millis -= (offset.charAt(0) == '-' ? -minutes : minutes) * 60_000L;
        }
        Calendar ist = Calendar.getInstance(IST);
        ist.setTimeInMillis(millis);
        return String.format(java.util.Locale.ROOT, "%02d-%s-%d %02d:%02d IST",
                ist.get(Calendar.DAY_OF_MONTH), MONTHS[ist.get(Calendar.MONTH)], ist.get(Calendar.YEAR),
                ist.get(Calendar.HOUR_OF_DAY), ist.get(Calendar.MINUTE));
    }

    /** A date, or a date and time, from the agent. */
    public static String when(String value) {
        return value.contains("T") ? dateTime(value) : date(value);
    }

    /** The text of a value. The unit is in the header, never in the cell, except for the percent sign. */
    public static String value(Object value, Column column) {
        if (value == null || value == org.json.JSONObject.NULL) {
            return "-";
        }
        if (value instanceof Boolean b) {
            return b ? "Yes" : "No";
        }
        String format = column.format() == null ? "" : column.format();
        if (value instanceof Number n) {
            double d = n.doubleValue();
            return switch (format) {
                case "currency_inr" -> money(d, column);
                case "percent" -> number(d * 100, decimalsOr(column, 1)) + "%";
                case "decimal" -> number(d, decimalsOr(column, 2));
                case "integer" -> number(d, 0);
                default -> plain(n);
            };
        }
        String text = value.toString();
        return switch (format) {
            case "date" -> date(text);
            case "datetime" -> dateTime(text);
            case "month" -> month(text);
            default -> text;
        };
    }

    private static int decimalsOr(Column column, int fallback) {
        return column.decimals() != null ? column.decimals() : fallback;
    }

    private static String money(double value, Column column) {
        String scale = column.displayScale() == null ? "" : column.displayScale();
        return switch (scale) {
            case "Cr" -> number(value / 1e7, 2);
            case "lakh" -> number(value / 1e5, 2);
            default -> number(value, decimalsOr(column, 0));
        };
    }

    private static String plain(Number n) {
        if (n instanceof Integer || n instanceof Long) {
            return n.toString();
        }
        return BigDecimal.valueOf(n.doubleValue()).stripTrailingZeros().toPlainString();
    }

    /** The unit for a header, or null when the label already names it. */
    public static String unitOf(Column column) {
        if ("measure".equals(column.role()) && !"currency_inr".equals(column.format())) {
            return null;
        }
        String unit;
        if ("currency_inr".equals(column.format())) {
            unit = "Cr".equals(column.displayScale()) || "lakh".equals(column.displayScale()) ? "₹ " + column.displayScale() : "₹";
        } else {
            unit = column.unit();
        }
        return unit != null && !column.label().contains(unit) ? unit : null;
    }

    /** The label of a column with its unit, e.g. Sales (₹ Cr). */
    public static String header(Column column) {
        String unit = unitOf(column);
        return unit == null ? column.label() : column.label() + " (" + unit + ")";
    }

    /**
     * The parts of the agent's interpretation line, which it joins with " · ": what was measured, then how words were
     * read, the scope, the units and the data date.
     */
    /**
     * A heading longer than 12 characters on two lines, broken at the space nearest its middle. A table column is
     * then only as wide as the longer line (a wrapping TextView would take its whole maximum width).
     */
    public static String twoLines(String heading) {
        if (heading.length() <= 12) {
            return heading;
        }
        int middle = heading.length() / 2;
        int best = -1;
        for (int i = 0; i < heading.length(); i++) {
            if (heading.charAt(i) == ' ' && (best < 0 || Math.abs(i - middle) < Math.abs(best - middle))) {
                best = i;
            }
        }
        return best < 0 ? heading : heading.substring(0, best) + "\n" + heading.substring(best + 1);
    }

    public static java.util.List<String> parts(String interpretation) {
        java.util.List<String> parts = new java.util.ArrayList<>();
        for (String part : interpretation.split(" \u00B7 ")) {
            String trimmed = part.trim();
            if (!trimmed.isEmpty()) {
                parts.add(trimmed);
            }
        }
        return parts;
    }

    public static String bytes(long bytes) {
        if (bytes < 1024) {
            return bytes + " B";
        }
        return bytes < 1024 * 1024 ? number(bytes / 1024.0, 1) + " KB" : number(bytes / 1024.0 / 1024.0, 1) + " MB";
    }
}
