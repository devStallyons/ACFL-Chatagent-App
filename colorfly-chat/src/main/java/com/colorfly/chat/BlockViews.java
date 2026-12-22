package com.colorfly.chat;

import android.content.Context;
import android.content.res.ColorStateList;
import android.graphics.Outline;
import android.graphics.Typeface;
import android.graphics.drawable.Drawable;
import android.graphics.drawable.GradientDrawable;
import android.graphics.drawable.RippleDrawable;
import android.text.TextUtils;
import android.util.TypedValue;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.view.ViewOutlineProvider;
import android.widget.Button;
import android.widget.HorizontalScrollView;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.TableLayout;
import android.widget.TableRow;
import android.widget.TextView;
import androidx.core.content.ContextCompat;
import com.colorfly.chat.core.Answer;
import com.colorfly.chat.core.Block;
import com.colorfly.chat.core.Format;
import java.util.List;
import java.util.Map;

/** Draws the blocks of an answer as plain Android views. Flat: one accent colour, grey neutrals, rounded corners. */
final class BlockViews {

    interface Actions {
        void choose(Block.Clarification clarification, Block.Option option);

        void decide(Block.Confirmation confirmation, boolean approve);

        void download(Block.File file);

        void rate(String runId, String rating);

        void retry(Answer answer);

        void copy(Answer answer);
    }

    final Context context;
    final Actions actions;

    BlockViews(Context context, Actions actions) {
        this.context = context;
        this.actions = actions;
    }

    /** A new view for a block. Text and tables keep their view while the answer streams (see AnswerView). */
    View create(Block block, Answer answer, Map<String, String> decisions) {
        if (block instanceof Block.Text t) {
            TextView view = body(t.text());
            view.setTextIsSelectable(true);
            return view;
        }
        if (block instanceof Block.Interpretation i) {
            return interpretation(i);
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
            return note(n);
        }
        if (block instanceof Block.Error e) {
            return error(e, answer);
        }
        if (block instanceof Block.Clarification c) {
            return clarification(c, answer.streaming());
        }
        if (block instanceof Block.File f) {
            return file(f);
        }
        if (block instanceof Block.Confirmation c) {
            return confirmation(c, decisions.get(c.confirmationId()));
        }
        return null;
    }

    /** True when the view of this block must be drawn again on every change (it depends on more than the block). */
    static boolean volatileView(Block block) {
        return block instanceof Block.Clarification || block instanceof Block.Confirmation || block instanceof Block.Error;
    }

    // --- blocks ---

    TextView body(String value) {
        TextView view = text(value, 15, R.color.colorfly_chat_text);
        view.setLineSpacing(0, 1.3f);
        selectable(view);
        return view;
    }

    /** A small upper-case label, e.g. above figures or example questions. */
    TextView label(String value) {
        TextView view = text(value.toUpperCase(java.util.Locale.getDefault()), 11, R.color.colorfly_chat_muted);
        view.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        view.setLetterSpacing(0.06f);
        view.setPadding(0, 0, 0, dp(8));
        return view;
    }

    /** Lets the user select part of a text to copy, without the grey focus box Android draws on keyboard focus. */
    void selectable(TextView view) {
        view.setTextIsSelectable(true);
        if (android.os.Build.VERSION.SDK_INT >= 26) {
            view.setDefaultFocusHighlightEnabled(false);
        }
    }

    /**
     * How the agent read the question. Collapsed: what was measured and the data date, on a light card. A tap shows
     * the rest (how words were read, the scope, the units), one per line.
     */
    private View interpretation(Block.Interpretation interpretation) {
        List<String> parts = Format.parts(interpretation.text());
        String headline = parts.isEmpty() ? interpretation.text() : parts.get(0);
        List<String> details = parts.size() > 1 ? parts.subList(1, parts.size()) : List.of();

        LinearLayout card = vertical();
        card.setBackground(ripple(round(R.color.colorfly_chat_surface, 0, 12)));
        padding(card, 12, 10);

        LinearLayout row = horizontal();
        row.setGravity(Gravity.TOP);
        ImageView icon = icon(R.drawable.colorfly_ic_filter, 16, R.color.colorfly_chat_accent);
        LinearLayout.LayoutParams iconParams = new LinearLayout.LayoutParams(dp(16), dp(16));
        iconParams.topMargin = dp(2);
        iconParams.rightMargin = dp(10);
        row.addView(icon, iconParams);

        LinearLayout texts = vertical();
        TextView title = text(headline, 13, R.color.colorfly_chat_text);
        title.setLineSpacing(0, 1.15f);
        texts.addView(title);
        String asOf = interpretation.asOf() == null ? null
                : context.getString(R.string.colorfly_chat_data_as_of, Format.when(interpretation.asOf()));
        if (asOf != null) {
            TextView date = text(asOf, 12, R.color.colorfly_chat_muted);
            date.setPadding(0, dp(3), 0, 0);
            texts.addView(date);
        }
        LinearLayout more = vertical();
        more.setVisibility(View.GONE);
        more.setPadding(0, dp(6), 0, 0);
        for (String detail : details) {
            TextView line = text("\u2022  " + detail, 12, R.color.colorfly_chat_muted);
            line.setLineSpacing(0, 1.15f);
            line.setPadding(0, dp(2), 0, 0);
            more.addView(line);
        }
        texts.addView(more);
        row.addView(texts, weighted());

        if (!details.isEmpty()) {
            ImageView chevron = icon(R.drawable.colorfly_ic_chevron, 18, R.color.colorfly_chat_muted);
            LinearLayout.LayoutParams chevronParams = new LinearLayout.LayoutParams(dp(18), dp(18));
            chevronParams.leftMargin = dp(8);
            chevronParams.topMargin = dp(1);
            row.addView(chevron, chevronParams);
            card.setClickable(true);
            card.setFocusable(true);
            card.setContentDescription(context.getString(R.string.colorfly_chat_how_read));
            card.setOnClickListener(v -> {
                boolean open = more.getVisibility() != View.VISIBLE;
                more.setVisibility(open ? View.VISIBLE : View.GONE);
                chevron.animate().rotation(open ? 180f : 0f).setDuration(150).start();
            });
        }
        card.addView(row);
        return card;
    }

    private View figures(Block.Figures figures) {
        LinearLayout grid = vertical();
        List<Block.Figure> items = figures.items();
        for (int i = 0; i < items.size(); i += 2) {
            LinearLayout line = horizontal();
            line.addView(figure(items.get(i)), cell(i + 1 < items.size()));
            if (i + 1 < items.size()) {
                line.addView(figure(items.get(i + 1)), cell(false));
            }
            LinearLayout.LayoutParams lineParams = matchWrap();
            if (i + 2 < items.size()) {
                lineParams.bottomMargin = dp(8);
            }
            grid.addView(line, lineParams);
        }
        return grid;
    }

    private View figure(Block.Figure figure) {
        LinearLayout card = vertical();
        card.setBackground(round(R.color.colorfly_chat_surface, 0, 12));
        padding(card, 14, 12);
        TextView label = label(figure.label());
        label.setPadding(0, 0, 0, 0);
        label.setMaxLines(2);
        label.setEllipsize(TextUtils.TruncateAt.END);
        card.addView(label);
        TextView value = text(figure.value(), 24, R.color.colorfly_chat_text);
        value.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        value.setFontFeatureSettings("tnum");
        value.setLetterSpacing(-0.01f);
        value.setPadding(0, dp(6), 0, 0);
        card.addView(value);
        return card;
    }

    private LinearLayout.LayoutParams cell(boolean gapAfter) {
        LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.MATCH_PARENT, 1);
        if (gapAfter) {
            params.rightMargin = dp(8);
        }
        return params;
    }

    private View table(Block.Table table) {
        LinearLayout column = vertical();
        if (!table.caption().isEmpty()) {
            TextView caption = text(table.caption(), 14, R.color.colorfly_chat_text);
            caption.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
            caption.setPadding(0, 0, 0, dp(6));
            column.addView(caption);
        }
        TableLayout grid = new TableLayout(context);
        grid.setDividerDrawable(ContextCompat.getDrawable(context, R.drawable.colorfly_chat_divider));
        grid.setShowDividers(LinearLayout.SHOW_DIVIDER_MIDDLE);
        grid.addView(row(table.columns(), table.numeric(), true, false));
        for (int r = 0; r < table.rows().size(); r++) {
            grid.addView(row(table.rows().get(r), table.numeric(), false, false));
        }
        grid.setStretchAllColumns(true); // a narrow table still fills the card
        HorizontalScrollView scroll = new HorizontalScrollView(context);
        scroll.setFillViewport(true);
        scroll.setHorizontalScrollBarEnabled(false);
        // A soft fade at the edge shows there are more columns to the side.
        scroll.setHorizontalFadingEdgeEnabled(true);
        scroll.setFadingEdgeLength(dp(28));
        scroll.addView(grid);

        LinearLayout frame = vertical();
        frame.setBackground(round(R.color.colorfly_chat_bg, R.color.colorfly_chat_border, 12));
        clip(frame, 12);
        frame.setPadding(dp(1), dp(1), dp(1), dp(1));
        frame.addView(scroll);
        column.addView(frame);
        return column;
    }

    private TableRow row(List<String> cells, boolean[] numeric, boolean header, boolean striped) {
        TableRow row = new TableRow(context);
        if (header) {
            row.setBackgroundColor(color(R.color.colorfly_chat_surface));
        } else if (striped) {
            row.setBackgroundColor(color(R.color.colorfly_chat_stripe));
        }
        for (int i = 0; i < cells.size(); i++) {
            TextView cell = header ? label(Format.twoLines(cells.get(i))) : text(cells.get(i), 13, R.color.colorfly_chat_text);
            if (!header && i == 0 && isRank(cells.get(i))) {
                cell.setTextColor(color(R.color.colorfly_chat_muted)); // a rank column stays quiet
            }
            boolean number = i < numeric.length && numeric[i];
            cell.setGravity(number ? Gravity.END : Gravity.START);
            if (number) {
                cell.setFontFeatureSettings("tnum"); // digits line up
            }
            // Long headings go on two lines (Format.twoLines), so a phone shows three or four columns without scrolling.
            cell.setMaxWidth(dp(220));
            if (header) {
                cell.setLetterSpacing(0.03f); // a little tighter than other labels, to save width
            }
            cell.setPadding(dp(8), dp(header ? 9 : 10), dp(8), dp(header ? 9 : 10));
            row.addView(cell);
        }
        return row;
    }

    private static boolean isRank(String value) {
        return value.matches("\\d{1,3}");
    }

    private View bars(Block.Bars bars) {
        LinearLayout column = vertical();
        column.setPadding(0, dp(4), 0, 0);
        if (!bars.alt().isEmpty()) {
            column.setContentDescription(bars.alt());
        }
        TextView caption = text(bars.caption(), 14, R.color.colorfly_chat_text);
        caption.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        caption.setPadding(0, 0, 0, dp(10));
        column.addView(caption);
        for (int i = 0; i < bars.items().size(); i++) {
            Block.Bar bar = bars.items().get(i);
            LinearLayout labels = horizontal();
            TextView label = text(bar.label(), 13, R.color.colorfly_chat_text);
            label.setSingleLine(true);
            label.setEllipsize(TextUtils.TruncateAt.END);
            labels.addView(label, weighted());
            TextView value = text(bar.value(), 13, R.color.colorfly_chat_muted);
            value.setFontFeatureSettings("tnum");
            value.setPadding(dp(8), 0, 0, 0);
            labels.addView(value);
            column.addView(labels);

            LinearLayout track = horizontal();
            track.setBackground(round(R.color.colorfly_chat_surface, 0, 4));
            View fill = new View(context);
            fill.setBackground(round(R.color.colorfly_chat_accent, 0, 4));
            float share = (float) Math.max(0, Math.min(100, bar.share()));
            if (share > 0 && share < 1.5f) {
                share = 1.5f; // a tiny value still shows
            }
            track.addView(fill, new LinearLayout.LayoutParams(0, dp(6), share));
            track.addView(new View(context), new LinearLayout.LayoutParams(0, dp(6), 100 - share));
            LinearLayout.LayoutParams trackParams = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, dp(6));
            trackParams.topMargin = dp(5);
            trackParams.bottomMargin = i + 1 < bars.items().size() ? dp(12) : 0;
            column.addView(track, trackParams);
        }
        return column;
    }

    private View note(Block.Note note) {
        LinearLayout row = horizontal();
        row.setGravity(Gravity.TOP);
        int textColor = note.warning() ? R.color.colorfly_chat_warning : R.color.colorfly_chat_muted;
        if (note.warning()) {
            row.setBackground(round(R.color.colorfly_chat_warning_bg, 0, 10));
            padding(row, 12, 10);
        }
        LinearLayout.LayoutParams iconParams = new LinearLayout.LayoutParams(dp(15), dp(15));
        iconParams.topMargin = dp(2);
        iconParams.rightMargin = dp(8);
        row.addView(icon(note.warning() ? R.drawable.colorfly_ic_warning : R.drawable.colorfly_ic_info, 15, textColor), iconParams);
        row.addView(text(note.text(), 13, textColor), weighted());
        return row;
    }

    private View error(Block.Error error, Answer answer) {
        LinearLayout card = vertical();
        card.setBackground(round(R.color.colorfly_chat_error_bg, 0, 10));
        padding(card, 12, 10);
        LinearLayout row = horizontal();
        row.setGravity(Gravity.TOP);
        LinearLayout.LayoutParams iconParams = new LinearLayout.LayoutParams(dp(15), dp(15));
        iconParams.topMargin = dp(2);
        iconParams.rightMargin = dp(8);
        row.addView(icon(R.drawable.colorfly_ic_warning, 15, R.color.colorfly_chat_error), iconParams);
        row.addView(text(error.text(), 14, R.color.colorfly_chat_error), weighted());
        card.addView(row);
        if (!answer.streaming()) {
            Button retry = link(context.getString(R.string.colorfly_chat_retry), R.color.colorfly_chat_error);
            retry.setOnClickListener(v -> actions.retry(answer));
            LinearLayout.LayoutParams params = wrap();
            params.topMargin = dp(2);
            params.gravity = Gravity.START;
            card.addView(retry, params);
        }
        return card;
    }

    private View clarification(Block.Clarification clarification, boolean streaming) {
        LinearLayout column = vertical();
        column.addView(body(clarification.question()));
        if (clarification.answered()) {
            return column;
        }
        for (Block.Option option : clarification.options()) {
            Button pill = pill(option.label());
            pill.setEnabled(!streaming);
            pill.setOnClickListener(v -> actions.choose(clarification, option));
            LinearLayout.LayoutParams params = wrap();
            params.topMargin = dp(8);
            column.addView(pill, params);
        }
        if (clarification.allowFreeText()) {
            TextView own = text(context.getString(R.string.colorfly_chat_own_answer), 12, R.color.colorfly_chat_muted);
            own.setPadding(0, dp(8), 0, 0);
            column.addView(own);
        }
        return column;
    }

    private View file(Block.File file) {
        LinearLayout row = horizontal();
        row.setGravity(Gravity.CENTER_VERTICAL);
        row.setBackground(round(R.color.colorfly_chat_bg, R.color.colorfly_chat_border, 12));
        padding(row, 12, 10);

        ImageView icon = icon(R.drawable.colorfly_ic_file, 20, R.color.colorfly_chat_accent);
        icon.setBackground(round(R.color.colorfly_chat_accent_soft, 0, 8));
        icon.setScaleType(ImageView.ScaleType.CENTER);
        LinearLayout.LayoutParams iconParams = new LinearLayout.LayoutParams(dp(40), dp(40));
        iconParams.rightMargin = dp(12);
        row.addView(icon, iconParams);

        LinearLayout names = vertical();
        TextView name = text(file.fileName(), 14, R.color.colorfly_chat_text);
        name.setEllipsize(TextUtils.TruncateAt.MIDDLE);
        name.setSingleLine(true);
        names.addView(name);
        names.addView(text(file.expired() ? context.getString(R.string.colorfly_chat_file_expired) : file.detail(), 12, R.color.colorfly_chat_muted));
        row.addView(names, weighted());
        if (!file.expired()) {
            Button open = pill(context.getString(R.string.colorfly_chat_open_file));
            open.setOnClickListener(v -> actions.download(file));
            LinearLayout.LayoutParams params = wrap();
            params.leftMargin = dp(8);
            row.addView(open, params);
        }
        return row;
    }

    private View confirmation(Block.Confirmation confirmation, String decision) {
        LinearLayout card = vertical();
        card.setBackground(round(R.color.colorfly_chat_bg, R.color.colorfly_chat_border, 12));
        padding(card, 14, 12);
        TextView summary = text(confirmation.summary(), 15, R.color.colorfly_chat_text);
        summary.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        card.addView(summary);
        String to = String.join(" · ", java.util.stream.Stream.of(confirmation.channel(), confirmation.recipient(), confirmation.detail())
                .filter(s -> s != null && !s.isEmpty()).toArray(String[]::new));
        if (!to.isEmpty()) {
            TextView detail = text(to, 13, R.color.colorfly_chat_muted);
            detail.setPadding(0, dp(2), 0, 0);
            card.addView(detail);
        }
        if (decision != null) {
            LinearLayout done = horizontal();
            done.setGravity(Gravity.CENTER_VERTICAL);
            done.setPadding(0, dp(10), 0, 0);
            LinearLayout.LayoutParams iconParams = new LinearLayout.LayoutParams(dp(16), dp(16));
            iconParams.rightMargin = dp(6);
            done.addView(icon(R.drawable.colorfly_ic_check, 16, R.color.colorfly_chat_accent), iconParams);
            done.addView(text(decision, 14, R.color.colorfly_chat_text), weighted());
            card.addView(done);
            return card;
        }
        LinearLayout buttons = horizontal();
        buttons.setPadding(0, dp(12), 0, 0);
        Button approve = filled(context.getString(R.string.colorfly_chat_approve));
        approve.setOnClickListener(v -> actions.decide(confirmation, true));
        Button reject = pill(context.getString(R.string.colorfly_chat_reject));
        reject.setOnClickListener(v -> actions.decide(confirmation, false));
        buttons.addView(approve, wrap());
        LinearLayout.LayoutParams gap = wrap();
        gap.leftMargin = dp(8);
        buttons.addView(reject, gap);
        card.addView(buttons);
        return card;
    }

    // --- small view helpers ---

    TextView text(String value, int sp, int colorRes) {
        TextView view = new TextView(context);
        view.setText(value);
        view.setTextSize(TypedValue.COMPLEX_UNIT_SP, sp);
        view.setTextColor(color(colorRes));
        view.setIncludeFontPadding(true);
        return view;
    }

    ImageView icon(int drawable, int sizeDp, int tintRes) {
        ImageView view = new ImageView(context);
        view.setImageResource(drawable);
        view.setImageTintList(ColorStateList.valueOf(color(tintRes)));
        view.setMinimumWidth(dp(sizeDp));
        view.setMinimumHeight(dp(sizeDp));
        return view;
    }

    /** A round icon button with a ripple, e.g. copy or thumbs up. */
    ImageView iconButton(int drawable, int tintRes, String description) {
        ImageView view = icon(drawable, 18, tintRes);
        view.setScaleType(ImageView.ScaleType.FIT_CENTER);
        view.setPadding(dp(9), dp(9), dp(9), dp(9)); // an 18 dp icon in a 36 dp touch target
        view.setContentDescription(description);
        view.setBackground(ripple(round(android.R.color.transparent, 0, 18)));
        view.setClickable(true);
        view.setFocusable(true);
        return view;
    }

    LinearLayout vertical() {
        LinearLayout layout = new LinearLayout(context);
        layout.setOrientation(LinearLayout.VERTICAL);
        return layout;
    }

    LinearLayout horizontal() {
        LinearLayout layout = new LinearLayout(context);
        layout.setOrientation(LinearLayout.HORIZONTAL);
        return layout;
    }

    /** An outlined, fully rounded button: options, Open, Reject. */
    Button pill(String label) {
        Button button = new Button(context, null, 0, R.style.ColorflyChat_Button_Outlined);
        button.setText(label);
        button.setAllCaps(false);
        button.setBackground(ripple(stateful(round(android.R.color.transparent, R.color.colorfly_chat_accent, 20),
                round(android.R.color.transparent, R.color.colorfly_chat_disabled, 20))));
        button.setTextColor(new ColorStateList(new int[][] {{-android.R.attr.state_enabled}, {}},
                new int[] {color(R.color.colorfly_chat_muted), color(R.color.colorfly_chat_accent)}));
        button.setMinHeight(dp(36));
        button.setMinimumHeight(dp(36));
        button.setPadding(dp(16), 0, dp(16), 0);
        return button;
    }

    private Button filled(String label) {
        Button button = new Button(context, null, 0, R.style.ColorflyChat_Button_Filled);
        button.setText(label);
        button.setAllCaps(false);
        button.setBackground(ripple(round(R.color.colorfly_chat_accent, 0, 20)));
        button.setMinHeight(dp(36));
        button.setMinimumHeight(dp(36));
        button.setPadding(dp(18), 0, dp(18), 0);
        return button;
    }

    private Button link(String label, int colorRes) {
        Button button = new Button(context, null, 0, R.style.ColorflyChat_Button_Link);
        button.setText(label);
        button.setAllCaps(false);
        button.setTextColor(color(colorRes));
        button.setPadding(0, 0, 0, 0);
        return button;
    }

    GradientDrawable round(int fillRes, int strokeRes, int radiusDp) {
        GradientDrawable shape = new GradientDrawable();
        shape.setColor(color(fillRes));
        if (strokeRes != 0) {
            shape.setStroke(dp(1), color(strokeRes));
        }
        shape.setCornerRadius(dp(radiusDp));
        return shape;
    }

    private Drawable stateful(Drawable enabled, Drawable disabled) {
        android.graphics.drawable.StateListDrawable states = new android.graphics.drawable.StateListDrawable();
        states.addState(new int[] {-android.R.attr.state_enabled}, disabled);
        states.addState(new int[] {}, enabled);
        return states;
    }

    Drawable ripple(Drawable content) {
        int pressed = (color(R.color.colorfly_chat_accent) & 0x00FFFFFF) | 0x22000000;
        return new RippleDrawable(ColorStateList.valueOf(pressed), content, null);
    }

    void clip(View view, int radiusDp) {
        view.setOutlineProvider(new ViewOutlineProvider() {
            @Override
            public void getOutline(View v, Outline outline) {
                outline.setRoundRect(0, 0, v.getWidth(), v.getHeight(), dp(radiusDp));
            }
        });
        view.setClipToOutline(true);
    }

    void padding(View view, int horizontalDp, int verticalDp) {
        view.setPadding(dp(horizontalDp), dp(verticalDp), dp(horizontalDp), dp(verticalDp));
    }

    LinearLayout.LayoutParams matchWrap() {
        return new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
    }

    LinearLayout.LayoutParams wrap() {
        return new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WRAP_CONTENT, ViewGroup.LayoutParams.WRAP_CONTENT);
    }

    LinearLayout.LayoutParams weighted() {
        return new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1);
    }

    int color(int res) {
        return ContextCompat.getColor(context, res);
    }

    int dp(int value) {
        return Math.round(value * context.getResources().getDisplayMetrics().density);
    }
}
