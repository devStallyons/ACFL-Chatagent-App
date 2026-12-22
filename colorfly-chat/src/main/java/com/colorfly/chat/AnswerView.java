package com.colorfly.chat;

import android.animation.ObjectAnimator;
import android.animation.ValueAnimator;
import android.annotation.SuppressLint;
import android.graphics.Typeface;
import android.view.Gravity;
import android.view.View;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.TextView;
import com.colorfly.chat.core.Answer;
import com.colorfly.chat.core.Block;
import java.util.ArrayList;
import java.util.IdentityHashMap;
import java.util.List;
import java.util.Map;

/**
 * One answer on screen: a small header, its blocks, the typing dots with the agent's step while it streams, and
 * copy and rating once it is done. Block views are kept between updates, so streaming text does not rebuild tables
 * (their sideways scroll stays) and the dots keep their rhythm.
 */
@SuppressLint("ViewConstructor")
final class AnswerView extends LinearLayout {

    private final BlockViews views;
    private final TextView header;
    private final LinearLayout blocks;
    private final LinearLayout status;
    private final TextView step;
    private final LinearLayout footer;
    private final View divider;
    private final List<ObjectAnimator> dots = new ArrayList<>();
    private final Map<Block, View> cache = new IdentityHashMap<>();

    AnswerView(BlockViews views) {
        super(views.context);
        this.views = views;
        setOrientation(VERTICAL);
        // Each answer is a white card on the grey page.
        setBackground(views.round(R.color.colorfly_chat_bg, R.color.colorfly_chat_border, 16));
        setPadding(views.dp(14), views.dp(12), views.dp(14), views.dp(6));

        // A small mark of the assistant, then "Assistant · 16:30".
        LinearLayout top = views.horizontal();
        top.setGravity(Gravity.CENTER_VERTICAL);
        top.setPadding(0, 0, 0, views.dp(10));
        ImageView mark = views.icon(R.drawable.colorfly_ic_chat, 12, R.color.colorfly_chat_accent);
        mark.setScaleType(ImageView.ScaleType.FIT_CENTER);
        mark.setPadding(views.dp(5), views.dp(5), views.dp(5), views.dp(5));
        mark.setBackground(views.round(R.color.colorfly_chat_accent_soft, 0, 11));
        LayoutParams markParams = new LayoutParams(views.dp(22), views.dp(22));
        markParams.rightMargin = views.dp(8);
        top.addView(mark, markParams);
        header = views.text("", 12, R.color.colorfly_chat_muted);
        header.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        top.addView(header);
        addView(top);

        blocks = views.vertical();
        addView(blocks, views.matchWrap());

        // While it streams: three dots and the agent's step, in a soft pill.
        status = views.horizontal();
        status.setGravity(Gravity.CENTER_VERTICAL);
        status.setBackground(views.round(R.color.colorfly_chat_accent_soft, 0, 14));
        status.setPadding(views.dp(12), views.dp(7), views.dp(12), views.dp(7));
        for (int i = 0; i < 3; i++) {
            View dot = new View(views.context);
            dot.setBackground(views.round(R.color.colorfly_chat_accent, 0, 3));
            LayoutParams params = new LayoutParams(views.dp(6), views.dp(6));
            params.rightMargin = views.dp(4);
            status.addView(dot, params);
            ObjectAnimator pulse = ObjectAnimator.ofFloat(dot, View.ALPHA, 0.25f, 1f);
            pulse.setDuration(500);
            pulse.setStartDelay(i * 160L);
            pulse.setRepeatCount(ValueAnimator.INFINITE);
            pulse.setRepeatMode(ValueAnimator.REVERSE);
            dots.add(pulse);
        }
        step = views.text("", 13, R.color.colorfly_chat_accent);
        step.setPadding(views.dp(4), 0, 0, 0);
        status.addView(step);
        LayoutParams statusParams = new LayoutParams(LayoutParams.WRAP_CONTENT, LayoutParams.WRAP_CONTENT);
        statusParams.bottomMargin = views.dp(8);
        addView(status, statusParams);

        divider = new View(views.context);
        divider.setBackgroundColor(views.color(R.color.colorfly_chat_border));
        LayoutParams dividerParams = new LayoutParams(LayoutParams.MATCH_PARENT, views.dp(1));
        dividerParams.topMargin = views.dp(12);
        dividerParams.bottomMargin = views.dp(2);
        addView(divider, dividerParams);

        footer = views.horizontal();
        footer.setGravity(Gravity.CENTER_VERTICAL);
        footer.setPadding(0, views.dp(2), 0, 0);
        LayoutParams footerParams = new LayoutParams(LayoutParams.WRAP_CONTENT, LayoutParams.WRAP_CONTENT);
        footerParams.leftMargin = -views.dp(9);
        addView(footer, footerParams);
    }

    void bind(Answer answer, String time, Map<String, String> decisions, Map<String, String> ratings) {
        header.setText(views.context.getString(R.string.colorfly_chat_assistant) + (time == null ? "" : " · " + time));

        blocks.removeAllViews();
        List<Block> list = answer.blocks();
        for (int i = 0; i < list.size(); i++) {
            Block block = list.get(i);
            View view = cache.get(block);
            if (view == null || BlockViews.volatileView(block)) {
                view = views.create(block, answer, decisions);
                if (view == null) {
                    continue;
                }
                cache.put(block, view);
            } else if (block instanceof Block.Text t && view instanceof TextView text && !text.getText().toString().equals(t.text())) {
                text.setText(t.text());
            }
            if (block instanceof Block.Text t && t.text().isEmpty()) {
                continue;
            }
            LayoutParams params = views.matchWrap();
            params.bottomMargin = i + 1 < list.size() || answer.streaming() ? views.dp(12) : 0;
            blocks.addView(view, params);
        }

        boolean streaming = answer.streaming();
        status.setVisibility(streaming ? VISIBLE : GONE);
        if (streaming) {
            step.setText(answer.step() == null ? views.context.getString(R.string.colorfly_chat_thinking) : answer.step());
            for (ObjectAnimator dot : dots) {
                if (!dot.isStarted()) {
                    dot.start();
                }
            }
        } else {
            for (ObjectAnimator dot : dots) {
                dot.cancel();
            }
        }

        footer.removeAllViews();
        // No copy or rating for an answer that only asks back.
        boolean asksBack = !list.isEmpty() && list.get(list.size() - 1) instanceof Block.Clarification;
        boolean showFooter = answer.finished() && !asksBack;
        footer.setVisibility(showFooter ? VISIBLE : GONE);
        divider.setVisibility(showFooter ? VISIBLE : GONE);
        if (showFooter) {
            ImageView copy = views.iconButton(R.drawable.colorfly_ic_copy, R.color.colorfly_chat_muted, views.context.getString(R.string.colorfly_chat_copy));
            copy.setOnClickListener(v -> views.actions.copy(answer));
            footer.addView(copy, button());
            String rating = ratings.get(answer.runId());
            ImageView up = views.iconButton(R.drawable.colorfly_ic_thumb_up,
                    "up".equals(rating) ? R.color.colorfly_chat_accent : R.color.colorfly_chat_muted,
                    views.context.getString(R.string.colorfly_chat_helpful));
            ImageView down = views.iconButton(R.drawable.colorfly_ic_thumb_down,
                    "down".equals(rating) ? R.color.colorfly_chat_accent : R.color.colorfly_chat_muted,
                    views.context.getString(R.string.colorfly_chat_not_helpful));
            if (rating == null) {
                up.setOnClickListener(v -> views.actions.rate(answer.runId(), "up"));
                down.setOnClickListener(v -> views.actions.rate(answer.runId(), "down"));
            } else {
                up.setClickable(false);
                down.setClickable(false);
            }
            footer.addView(up, button());
            footer.addView(down, button());
            if (rating != null) {
                TextView thanks = views.text(views.context.getString(R.string.colorfly_chat_thanks), 12, R.color.colorfly_chat_muted);
                thanks.setPadding(views.dp(4), 0, 0, 0);
                footer.addView(thanks);
            }
        }
    }

    private LayoutParams button() {
        return new LayoutParams(views.dp(36), views.dp(36));
    }

    @Override
    protected void onDetachedFromWindow() {
        super.onDetachedFromWindow();
        for (ObjectAnimator dot : dots) {
            dot.cancel();
        }
    }
}
