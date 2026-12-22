package com.colorfly.chat;

import android.content.Context;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.text.TextUtils;
import android.util.TypedValue;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.widget.Button;
import android.widget.HorizontalScrollView;
import android.widget.LinearLayout;
import android.widget.TableLayout;
import android.widget.TableRow;
import android.widget.TextView;
import androidx.core.content.ContextCompat;
import com.colorfly.chat.R;
import com.colorfly.chat.core.Answer;
import com.colorfly.chat.core.Block;
import com.colorfly.chat.core.Format;
import java.util.Map;

/** Draws the blocks of an answer as plain Android views. Flat: one accent colour, grey neutrals. */
final class BlockViews {

    interface Actions {
        void choose(Block.Clarification clarification, Block.Option option);

        void decide(Block.Confirmation confirmation, boolean approve);

        void download(Block.File file);

        void rate(String runId, String rating);
    }

    private final Context context;
    private final Actions actions;

    BlockViews(Context context, Actions actions) {
        this.context = context;
        this.actions = actions;
    }

    /** The whole answer: its blocks, the current step while it streams, and the rating once it finished. */
    void renderAnswer(LinearLayout into, Answer answer, Map<String, String> decisions, Map<String, String> ratings) {
        into.removeAllViews();
        for (Block block : answer.blocks()) {
            View view = render(block, answer.streaming(), decisions);
            if (view != null) {
                into.addView(view, spaced());
            }
        }
        if (answer.streaming()) {
            TextView step = text(answer.step() == null ? "Thinking…" : answer.step() + "…", 14, R.color.colorfly_chat_muted);
            step.setTypeface(null, Typeface.ITALIC);
            into.addView(step, spaced());
        } else if (answer.finished()) {
            into.addView(rating(answer.runId(), ratings.get(answer.runId())), spaced());
        }
    }

    private View render(Block block, boolean streaming, Map<String, String> decisions) {
        if (block instanceof Block.Text t) {
            return t.text().isEmpty() ? null : selectable(text(t.text(), 15, R.color.colorfly_chat_text));
        }
        if (block instanceof Block.Interpretation i) {
            String asOf = i.asOf() == null ? "" : "\nData as of " + Format.when(i.asOf());
            TextView view = text(i.text() + asOf, 13, R.color.colorfly_chat_muted);
            view.setBackground(box(R.color.colorfly_chat_surface, R.color.colorfly_chat_border));
            pad(view, 10);
            return view;
        }
        if (block instanceof Block.Figures f) {
            return figures(f);
        }
        if (block instanceof Block.Table t) {
            return table(t);
        }
        if (block instanceof Block.Bars b) {
            return bars(b);
        }
        if (block instanceof Block.Note n) {
            TextView view = text(n.text(), 13, n.warning() ? R.color.colorfly_chat_warning : R.color.colorfly_chat_muted);
            if (n.warning()) {
                view.setBackground(box(R.color.colorfly_chat_warning_bg, R.color.colorfly_chat_warning_bg));
                pad(view, 10);
            }
            return view;
        }
        if (block instanceof Block.Error e) {
            TextView view = text(e.text(), 14, R.color.colorfly_chat_error);
            view.setBackground(box(R.color.colorfly_chat_error_bg, R.color.colorfly_chat_error_bg));
            pad(view, 10);
            return view;
        }
        if (block instanceof Block.Clarification c) {
            return clarification(c, streaming);
        }
        if (block instanceof Block.File f) {
            return file(f);
        }
        if (block instanceof Block.Confirmation c) {
            return confirmation(c, decisions.get(c.confirmationId()));
        }
        return null;
    }

    private View figures(Block.Figures figures) {
        LinearLayout column = vertical();
        for (Block.Figure figure : figures.items()) {
            LinearLayout card = vertical();
            card.setBackground(box(R.color.colorfly_chat_surface, R.color.colorfly_chat_border));
            pad(card, 12);
            card.addView(text(figure.label(), 13, R.color.colorfly_chat_muted));
            TextView value = text(figure.value(), 22, R.color.colorfly_chat_text);
            value.setTypeface(null, Typeface.BOLD);
            card.addView(value);
            column.addView(card, spaced());
        }
        return column;
    }

    private View table(Block.Table table) {
        LinearLayout column = vertical();
        if (!table.caption().isEmpty()) {
            TextView caption = text(table.caption(), 14, R.color.colorfly_chat_text);
            caption.setTypeface(null, Typeface.BOLD);
            column.addView(caption, spaced());
        }
        TableLayout grid = new TableLayout(context);
        grid.setBackground(box(R.color.colorfly_chat_bg, R.color.colorfly_chat_border));
        grid.addView(row(table.columns(), table.numeric(), true));
        for (int r = 0; r < table.rows().size(); r++) {
            grid.addView(row(table.rows().get(r), table.numeric(), false));
        }
        HorizontalScrollView scroll = new HorizontalScrollView(context);
        scroll.addView(grid);
        column.addView(scroll);
        return column;
    }

    private TableRow row(java.util.List<String> cells, boolean[] numeric, boolean header) {
        TableRow row = new TableRow(context);
        if (header) {
            row.setBackgroundColor(color(R.color.colorfly_chat_surface));
        }
        for (int i = 0; i < cells.size(); i++) {
            TextView cell = text(cells.get(i), 13, header ? R.color.colorfly_chat_muted : R.color.colorfly_chat_text);
            if (header) {
                cell.setTypeface(null, Typeface.BOLD);
            }
            cell.setGravity(i < numeric.length && numeric[i] ? Gravity.END : Gravity.START);
            cell.setMaxWidth(dp(220));
            cell.setPadding(dp(10), dp(6), dp(10), dp(6));
            row.addView(cell);
        }
        return row;
    }

    private View bars(Block.Bars bars) {
        LinearLayout column = vertical();
        if (!bars.alt().isEmpty()) {
            column.setContentDescription(bars.alt());
        }
        TextView caption = text(bars.caption(), 14, R.color.colorfly_chat_text);
        caption.setTypeface(null, Typeface.BOLD);
        column.addView(caption, spaced());
        for (Block.Bar bar : bars.items()) {
            LinearLayout labels = new LinearLayout(context);
            TextView label = text(bar.label(), 13, R.color.colorfly_chat_text);
            labels.addView(label, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1));
            labels.addView(text(bar.value(), 13, R.color.colorfly_chat_muted));
            column.addView(labels);

            LinearLayout track = new LinearLayout(context);
            track.setBackground(box(R.color.colorfly_chat_surface, R.color.colorfly_chat_surface));
            View fill = new View(context);
            fill.setBackground(box(R.color.colorfly_chat_accent, R.color.colorfly_chat_accent));
            float share = (float) Math.max(0, Math.min(100, bar.share()));
            track.addView(fill, new LinearLayout.LayoutParams(0, dp(8), share));
            track.addView(new View(context), new LinearLayout.LayoutParams(0, dp(8), 100 - share));
            LinearLayout.LayoutParams trackParams = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, dp(8));
            trackParams.bottomMargin = dp(8);
            trackParams.topMargin = dp(2);
            column.addView(track, trackParams);
        }
        return column;
    }

    private View clarification(Block.Clarification clarification, boolean streaming) {
        LinearLayout column = vertical();
        column.addView(selectable(text(clarification.question(), 15, R.color.colorfly_chat_text)), spaced());
        if (clarification.answered()) {
            return column;
        }
        for (Block.Option option : clarification.options()) {
            Button button = outlined(option.label());
            button.setEnabled(!streaming);
            button.setOnClickListener(v -> actions.choose(clarification, option));
            column.addView(button, spaced());
        }
        if (clarification.allowFreeText()) {
            column.addView(text("Or type your own answer below.", 12, R.color.colorfly_chat_muted));
        }
        return column;
    }

    private View file(Block.File file) {
        LinearLayout row = new LinearLayout(context);
        row.setGravity(Gravity.CENTER_VERTICAL);
        row.setBackground(box(R.color.colorfly_chat_surface, R.color.colorfly_chat_border));
        pad(row, 10);
        LinearLayout names = vertical();
        TextView name = text(file.fileName(), 14, R.color.colorfly_chat_text);
        name.setEllipsize(TextUtils.TruncateAt.MIDDLE);
        name.setSingleLine(true);
        names.addView(name);
        names.addView(text(file.expired() ? "This file has expired." : file.detail(), 12, R.color.colorfly_chat_muted));
        row.addView(names, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1));
        if (!file.expired()) {
            Button open = outlined("Open");
            open.setOnClickListener(v -> actions.download(file));
            row.addView(open);
        }
        return row;
    }

    private View confirmation(Block.Confirmation confirmation, String decision) {
        LinearLayout card = vertical();
        card.setBackground(box(R.color.colorfly_chat_surface, R.color.colorfly_chat_border));
        pad(card, 12);
        TextView summary = text(confirmation.summary(), 15, R.color.colorfly_chat_text);
        summary.setTypeface(null, Typeface.BOLD);
        card.addView(summary);
        String to = String.join(" · ", java.util.stream.Stream.of(confirmation.channel(), confirmation.recipient(), confirmation.detail())
                .filter(s -> s != null && !s.isEmpty()).toArray(String[]::new));
        if (!to.isEmpty()) {
            card.addView(text(to, 13, R.color.colorfly_chat_muted));
        }
        if (decision != null) {
            card.addView(text(decision, 14, R.color.colorfly_chat_text), spaced());
            return card;
        }
        LinearLayout buttons = new LinearLayout(context);
        Button approve = filled("Approve");
        approve.setOnClickListener(v -> actions.decide(confirmation, true));
        Button reject = outlined("Reject");
        reject.setOnClickListener(v -> actions.decide(confirmation, false));
        buttons.addView(approve);
        LinearLayout.LayoutParams gap = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        gap.leftMargin = dp(8);
        buttons.addView(reject, gap);
        card.addView(buttons, spaced());
        return card;
    }

    private View rating(String runId, String given) {
        LinearLayout row = new LinearLayout(context);
        row.setGravity(Gravity.CENTER_VERTICAL);
        if (given != null) {
            row.addView(text("Thanks for the feedback.", 12, R.color.colorfly_chat_muted));
            return row;
        }
        row.addView(text("Was this helpful?", 12, R.color.colorfly_chat_muted));
        Button up = link("Yes");
        up.setOnClickListener(v -> actions.rate(runId, "up"));
        Button down = link("No");
        down.setOnClickListener(v -> actions.rate(runId, "down"));
        row.addView(up);
        row.addView(down);
        return row;
    }

    // --- small view helpers ---

    TextView text(String value, int sp, int colorRes) {
        TextView view = new TextView(context);
        view.setText(value);
        view.setTextSize(TypedValue.COMPLEX_UNIT_SP, sp);
        view.setTextColor(color(colorRes));
        view.setLineSpacing(0, 1.15f);
        return view;
    }

    private static TextView selectable(TextView view) {
        view.setTextIsSelectable(true);
        return view;
    }

    private LinearLayout vertical() {
        LinearLayout layout = new LinearLayout(context);
        layout.setOrientation(LinearLayout.VERTICAL);
        return layout;
    }

    private Button outlined(String label) {
        Button button = new Button(context, null, 0, R.style.ColorflyChat_Button_Outlined);
        button.setText(label);
        button.setAllCaps(false);
        return button;
    }

    private Button filled(String label) {
        Button button = new Button(context, null, 0, R.style.ColorflyChat_Button_Filled);
        button.setText(label);
        button.setAllCaps(false);
        return button;
    }

    private Button link(String label) {
        Button button = new Button(context, null, 0, R.style.ColorflyChat_Button_Link);
        button.setText(label);
        button.setAllCaps(false);
        return button;
    }

    GradientDrawable box(int fillRes, int strokeRes) {
        GradientDrawable shape = new GradientDrawable();
        shape.setColor(color(fillRes));
        shape.setStroke(dp(1), color(strokeRes));
        shape.setCornerRadius(dp(8));
        return shape;
    }

    private void pad(View view, int dp) {
        view.setPadding(dp(dp), dp(dp), dp(dp), dp(dp));
    }

    private LinearLayout.LayoutParams spaced() {
        LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        params.bottomMargin = dp(8);
        return params;
    }

    int color(int res) {
        return ContextCompat.getColor(context, res);
    }

    int dp(int value) {
        return Math.round(value * context.getResources().getDisplayMetrics().density);
    }
}
