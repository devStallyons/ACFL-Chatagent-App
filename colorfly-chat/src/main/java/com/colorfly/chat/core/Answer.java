package com.colorfly.chat.core;

import java.util.ArrayList;
import java.util.Collections;
import java.util.List;
import java.util.Map;
import java.util.regex.Pattern;
import org.json.JSONArray;
import org.json.JSONObject;

/**
 * One answer of the agent, built from its AG-UI events as they stream in. The stream is not trusted: every field is
 * checked where it is used, and anything unknown or malformed is left out.
 */
public final class Answer {

    private static final Map<String, String> STEPS = Map.of(
            "understanding", "Understanding your question",
            "querying", "Fetching the figures",
            "composing", "Writing the answer",
            "exporting", "Preparing the file");
    private static final Pattern CONFIRMATION_ID = Pattern.compile("^cf_[0-9A-Z]{26}$");

    private final String runId;
    private final List<Block> blocks = new ArrayList<>();
    private String step;
    private boolean streaming = true;
    private boolean finished;

    public Answer(String runId) {
        this.runId = runId;
    }

    public String runId() {
        return runId;
    }

    public List<Block> blocks() {
        return Collections.unmodifiableList(blocks);
    }

    /** What the agent is doing now, in plain words, or null. */
    public String step() {
        return step;
    }

    public boolean streaming() {
        return streaming;
    }

    /** True when the run ended with RUN_FINISHED (not with an error or a lost connection). */
    public boolean finished() {
        return finished;
    }

    /** Applies one event. Returns true when the answer changed. */
    public boolean apply(JSONObject event) {
        if (!streaming) {
            return false;
        }
        switch (text(event.opt("type"))) {
            case "STEP_STARTED" -> step = stepLabel(text(event.opt("stepName")));
            case "STEP_FINISHED" -> step = null;
            case "TEXT_MESSAGE_START" -> blocks.add(new Block.Text(text(event.opt("messageId")), ""));
            case "TEXT_MESSAGE_CONTENT" -> appendText(text(event.opt("messageId")), text(event.opt("delta")));
            case "CUSTOM" -> {
                if (!(event.opt("value") instanceof JSONObject value)) {
                    return false;
                }
                List<Block> added = custom(text(event.opt("name")), value);
                if (added.isEmpty()) {
                    return false;
                }
                blocks.addAll(added);
            }
            case "RUN_FINISHED" -> {
                streaming = false;
                finished = true;
                step = null;
            }
            case "RUN_ERROR" -> {
                streaming = false;
                step = null;
                String message = text(event.opt("message"));
                String code = text(event.opt("code"));
                blocks.add(new Block.Error(!message.isEmpty() ? message
                        : "The answer failed (" + (code.isEmpty() ? "unknown error" : code) + ")."));
            }
            default -> {
                return false;
            }
        }
        return true;
    }

    /** Ends an answer whose stream stopped without RUN_FINISHED or RUN_ERROR, and says why. */
    public void end(String reason) {
        if (streaming) {
            streaming = false;
            step = null;
            blocks.add(new Block.Note(false, reason));
        }
    }

    /** The answer as plain text, for the clipboard: one paragraph per block, tables tab-separated. */
    public String plainText() {
        List<String> parts = new ArrayList<>();
        for (Block block : blocks) {
            String part = null;
            if (block instanceof Block.Text t) {
                part = t.text();
            } else if (block instanceof Block.Interpretation i) {
                part = i.text();
            } else if (block instanceof Block.Figures f) {
                List<String> lines = new ArrayList<>();
                f.items().forEach(item -> lines.add(item.label() + ": " + item.value()));
                part = String.join("\n", lines);
            } else if (block instanceof Block.Table t) {
                List<String> lines = new ArrayList<>();
                lines.add(String.join("\t", t.columns()));
                t.rows().forEach(row -> lines.add(String.join("\t", row)));
                part = String.join("\n", lines);
            } else if (block instanceof Block.Bars b) {
                List<String> lines = new ArrayList<>();
                lines.add(b.caption());
                b.items().forEach(item -> lines.add(item.label() + ": " + item.value()));
                part = String.join("\n", lines);
            } else if (block instanceof Block.Note n) {
                part = n.text();
            } else if (block instanceof Block.Clarification c) {
                part = c.question();
            }
            if (part != null && !part.isEmpty()) {
                parts.add(part);
            }
        }
        return String.join("\n\n", parts);
    }

    /** Ends an answer that the server refused, with the reason as an error. */
    public void fail(String message) {
        if (streaming) {
            streaming = false;
            step = null;
            blocks.add(new Block.Error(message));
        }
    }

    private static String stepLabel(String name) {
        String known = STEPS.get(name);
        if (known != null) {
            return known;
        }
        String words = name.replaceAll("[_-]+", " ").trim();
        return words.isEmpty() ? "Working" : Character.toUpperCase(words.charAt(0)) + words.substring(1);
    }

    private void appendText(String messageId, String delta) {
        for (Block block : blocks) {
            if (block instanceof Block.Text t && t.messageId().equals(messageId)) {
                t.append(delta);
                return;
            }
        }
        blocks.add(new Block.Text(messageId, delta));
    }

    private static List<Block> custom(String name, JSONObject value) {
        switch (name) {
            case "colorfly.interpretation": {
                String text = text(value.opt("text"));
                return text.isEmpty() ? List.of() : List.of(new Block.Interpretation(text, newestAsOf(value.opt("dataAsOf"))));
            }
            case "colorfly.table":
                return table(value);
            case "colorfly.chart": {
                Block bars = chart(value);
                return bars == null ? List.of() : List.of(bars);
            }
            case "colorfly.notice": {
                String text = text(value.opt("text"));
                return text.isEmpty() ? List.of() : List.of(new Block.Note("warning".equals(value.opt("level")), text));
            }
            case "colorfly.clarification":
                return clarification(value);
            case "colorfly.file":
                return file(value);
            case "colorfly.confirmation":
                return confirmation(value);
            default:
                return List.of(); // runStats and names added later are not shown
        }
    }

    private static String newestAsOf(Object value) {
        String newest = null;
        for (JSONObject entry : objects(value)) {
            String asOf = text(entry.opt("asOf"));
            if (!asOf.isEmpty() && (newest == null || asOf.compareTo(newest) > 0)) {
                newest = asOf;
            }
        }
        return newest;
    }

    private static Format.Column column(JSONObject value) {
        String label = text(value.opt("label"));
        return new Format.Column(
                label.isEmpty() ? text(value.opt("name")) : label,
                text(value.opt("type")),
                text(value.opt("format")),
                value.opt("decimals") instanceof Number n ? n.intValue() : null,
                value.opt("unit") instanceof String s ? s : null,
                value.opt("displayScale") instanceof String s ? s : null,
                value.opt("role") instanceof String s ? s : null);
    }

    private static boolean isNumeric(Format.Column c) {
        return List.of("integer", "decimal").contains(c.type())
                || List.of("integer", "decimal", "currency_inr", "percent").contains(c.format());
    }

    private static List<Block> table(JSONObject value) {
        List<Format.Column> columns = new ArrayList<>();
        for (JSONObject c : objects(value.opt("columns"))) {
            columns.add(column(c));
        }
        if (columns.isEmpty()) {
            return List.of();
        }

        List<List<String>> rows = new ArrayList<>();
        if (value.opt("rows") instanceof JSONArray raw) {
            for (int r = 0; r < raw.length(); r++) {
                if (raw.opt(r) instanceof JSONArray row) {
                    List<String> cells = new ArrayList<>();
                    for (int i = 0; i < columns.size(); i++) {
                        cells.add(Format.value(row.opt(i), columns.get(i)));
                    }
                    rows.add(cells);
                }
            }
        }

        // One row of measures reads better as figures, e.g. "total sales last month".
        boolean hasMeasure = columns.stream().anyMatch(c -> "measure".equals(c.role()));
        if (rows.size() == 1 && columns.size() <= 6 && hasMeasure) {
            List<Block.Figure> figures = new ArrayList<>();
            for (int i = 0; i < columns.size(); i++) {
                figures.add(new Block.Figure(Format.header(columns.get(i)), rows.get(0).get(i)));
            }
            return List.of(new Block.Figures(figures));
        }

        List<String> headers = new ArrayList<>();
        boolean[] numeric = new boolean[columns.size()];
        for (int i = 0; i < columns.size(); i++) {
            headers.add(Format.header(columns.get(i)));
            numeric[i] = isNumeric(columns.get(i));
        }
        List<Block> out = new ArrayList<>();
        out.add(new Block.Table(text(value.opt("title")), headers, numeric, rows));
        long total = value.opt("totalRows") instanceof Number n ? n.longValue() : rows.size();
        if (Boolean.TRUE.equals(value.opt("truncated")) || total > rows.size()) {
            out.add(new Block.Note(false, "Showing " + Format.number(rows.size(), 0) + " of " + Format.number(total, 0) + " rows."));
        }
        return out;
    }

    private static Block chart(JSONObject value) {
        List<JSONObject> series = objects(value.opt("series"));
        if (series.isEmpty() || !(value.opt("x") instanceof JSONObject x)) {
            return null;
        }
        JSONObject first = series.get(0);

        List<JSONObject> measures = objects(value.opt("y"));
        JSONObject measure = measures.stream()
                .filter(m -> m.opt("field") != null && m.opt("field").equals(first.opt("yField")))
                .findFirst()
                .orElse(measures.isEmpty() ? new JSONObject() : measures.get(0));
        Format.Column column = column(measure);

        String xType = text(x.opt("type"));
        List<String> labels = new ArrayList<>();
        if (x.opt("values") instanceof JSONArray values) {
            for (int i = 0; i < values.length(); i++) {
                String raw = text(values.opt(i));
                labels.add(switch (xType) {
                    case "month" -> Format.month(raw);
                    case "date" -> Format.date(raw);
                    default -> raw;
                });
            }
        }
        List<Double> data = new ArrayList<>();
        if (first.opt("data") instanceof JSONArray values) {
            for (int i = 0; i < values.length(); i++) {
                data.add(values.opt(i) instanceof Number n ? n.doubleValue() : null);
            }
        }
        double largest = 0;
        for (Double d : data) {
            if (d != null) {
                largest = Math.max(largest, Math.abs(d));
            }
        }

        List<Block.Bar> items = new ArrayList<>();
        for (int i = 0; i < labels.size(); i++) {
            Double v = i < data.size() ? data.get(i) : null;
            double share = largest > 0 && v != null ? Math.round(Math.abs(v) / largest * 1000) / 10.0 : 0;
            items.add(new Block.Bar(labels.get(i), Format.value(v, column), share));
        }
        if (items.isEmpty()) {
            return null;
        }

        String unit = Format.unitOf(column);
        String title = text(value.opt("title"));
        String caption = (title.isEmpty() ? column.label() : title)
                + (series.size() > 1 ? ": " + text(first.opt("label")) : "")
                + (unit != null ? " (" + unit + ")" : "");
        return new Block.Bars(caption, text(value.opt("altText")), items);
    }

    private static List<Block> clarification(JSONObject value) {
        String id = text(value.opt("clarificationId"));
        String question = text(value.opt("question"));
        if (id.isEmpty() || question.isEmpty()) {
            return List.of();
        }
        List<Block.Option> options = new ArrayList<>();
        for (JSONObject option : objects(value.opt("options"))) {
            String optionId = text(option.opt("id"));
            String label = text(option.opt("label"));
            if (!optionId.isEmpty() && !label.isEmpty()) {
                options.add(new Block.Option(optionId, label));
            }
        }
        return List.of(new Block.Clarification(id, question, options, Boolean.TRUE.equals(value.opt("allowFreeText"))));
    }

    private static List<Block> file(JSONObject value) {
        String fileId = text(value.opt("fileId"));
        String fileName = text(value.opt("fileName"));
        if (fileId.isEmpty() || fileName.isEmpty()) {
            return List.of();
        }
        List<String> parts = new ArrayList<>();
        String format = text(value.opt("format")).toUpperCase(java.util.Locale.ROOT);
        if (!format.isEmpty()) {
            parts.add(format);
        }
        if (value.opt("sizeBytes") instanceof Number n) {
            parts.add(Format.bytes(n.longValue()));
        }
        if (value.opt("rowCount") instanceof Number n) {
            parts.add(Format.number(n.doubleValue(), 0) + " rows");
        }
        return List.of(new Block.File(fileId, fileName, String.join(" · ", parts), Boolean.TRUE.equals(value.opt("expired"))));
    }

    private static List<Block> confirmation(JSONObject value) {
        String id = text(value.opt("confirmationId"));
        String summary = text(value.opt("summary"));
        String expiresAt = text(value.opt("expiresAt"));
        if (!CONFIRMATION_ID.matcher(id).matches() || summary.isEmpty() || expiresAt.isEmpty()) {
            return List.of();
        }
        JSONObject details = value.opt("details") instanceof JSONObject d ? d : new JSONObject();
        String channel = text(details.opt("channel"));
        channel = switch (channel) {
            case "whatsapp" -> "WhatsApp";
            case "email" -> "Email";
            default -> channel;
        };
        List<String> detail = new ArrayList<>();
        String format = text(details.opt("format")).toUpperCase(java.util.Locale.ROOT);
        if (!format.isEmpty()) {
            detail.add(format);
        }
        String fileName = text(details.opt("fileName"));
        if (!fileName.isEmpty()) {
            detail.add(fileName);
        }
        return List.of(new Block.Confirmation(id, summary, channel, text(details.opt("recipientMasked")), String.join(" · ", detail), expiresAt));
    }

    private static String text(Object value) {
        return value instanceof String s ? s : "";
    }

    private static List<JSONObject> objects(Object value) {
        List<JSONObject> out = new ArrayList<>();
        if (value instanceof JSONArray array) {
            for (int i = 0; i < array.length(); i++) {
                if (array.opt(i) instanceof JSONObject o) {
                    out.add(o);
                }
            }
        }
        return out;
    }
}
