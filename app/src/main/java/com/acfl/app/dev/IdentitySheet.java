package com.acfl.app.dev;

import android.app.Activity;
import android.content.res.ColorStateList;
import android.graphics.Color;
import android.graphics.Typeface;
import android.graphics.drawable.ColorDrawable;
import android.graphics.drawable.GradientDrawable;
import android.graphics.drawable.RippleDrawable;
import android.text.InputType;
import android.util.TypedValue;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.view.Window;
import android.view.WindowManager;
import android.widget.ArrayAdapter;
import android.widget.EditText;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.Spinner;
import android.widget.TextView;

import androidx.appcompat.app.AppCompatDialog;
import androidx.core.content.ContextCompat;
import androidx.core.graphics.Insets;
import androidx.core.view.ViewCompat;
import androidx.core.view.WindowInsetsCompat;

import com.acfl.app.R;

import java.util.ArrayList;
import java.util.List;

/** Development only: the bottom sheets of the user picker. Each user shows the role's full name, e.g. "Sales Officer". */
final class IdentitySheet {

    interface Chosen {
        void chosen(DevIdentity identity);
    }

    private final Activity activity;
    private final float density;

    IdentitySheet(Activity activity) {
        this.activity = activity;
        this.density = activity.getResources().getDisplayMetrics().density;
    }

    /** The users to chat as: the current one first, then the preset users, then "Another user". */
    void showUsers(DevIdentity.Tenant tenant, DevIdentity current, List<DevIdentity> presets, Chosen chosen, Runnable another) {
        AppCompatDialog dialog = sheet();
        LinearLayout list = new LinearLayout(activity);
        list.setOrientation(LinearLayout.VERTICAL);

        if (current != null) {
            list.addView(section("CURRENT"));
            list.addView(userRow(current, true, v -> {
                dialog.dismiss();
                chosen.chosen(current);
            }));
        }
        List<DevIdentity> others = new ArrayList<>();
        for (DevIdentity identity : presets) {
            if (!identity.equals(current)) {
                others.add(identity);
            }
        }
        if (!others.isEmpty()) {
            list.addView(section(current == null ? "CHOOSE A USER" : "SWITCH TO"));
            for (DevIdentity identity : others) {
                list.addView(userRow(identity, false, v -> {
                    dialog.dismiss();
                    chosen.chosen(identity);
                }));
            }
        }
        list.addView(section("OTHER"));
        list.addView(row(null, R.drawable.ic_add, "Another user", "Any role, with a user code you type", false, v -> {
            dialog.dismiss();
            another.run();
        }));

        ScrollView scroll = new ScrollView(activity);
        scroll.addView(list);
        dialog.setContentView(frame("Chat as", tenant.name(), scroll));
        open(dialog);
    }

    /** Any role and a typed user code. */
    void showAnother(DevIdentity.Tenant tenant, DevIdentity previous, Chosen chosen) {
        AppCompatDialog dialog = sheet();
        LinearLayout form = new LinearLayout(activity);
        form.setOrientation(LinearLayout.VERTICAL);
        form.setPadding(dp(20), 0, dp(20), 0);

        form.addView(fieldLabel("Role"));
        Spinner role = new Spinner(activity, Spinner.MODE_DROPDOWN);
        List<String> names = new ArrayList<>();
        for (String code : DevIdentity.ROLES) {
            String name = DevIdentity.roleName(code);
            names.add(name.equalsIgnoreCase(code) ? name : name + " (" + code + ")");
        }
        ArrayAdapter<String> roles = new ArrayAdapter<>(activity, android.R.layout.simple_spinner_item, names);
        roles.setDropDownViewResource(android.R.layout.simple_spinner_dropdown_item);
        role.setAdapter(roles);
        role.setSelection(Math.max(0, DevIdentity.ROLES.indexOf(previous == null ? "SO" : previous.role())));
        role.setBackground(dropdown());
        role.setPadding(dp(8), 0, dp(40), 0);
        role.setPopupBackgroundDrawable(rounded(R.color.acfl_card, 0, 12));
        form.addView(role, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, dp(52)));

        form.addView(fieldLabel("User code"));
        EditText code = new EditText(activity);
        code.setHint("e.g. the USER_CODE, or DealerCode for a dealer");
        code.setSingleLine(true);
        code.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_FLAG_CAP_CHARACTERS | InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS);
        code.setTextSize(TypedValue.COMPLEX_UNIT_SP, 16);
        code.setTextColor(color(R.color.acfl_text));
        code.setHintTextColor(color(R.color.acfl_muted));
        code.setBackground(field());
        code.setPadding(dp(16), 0, dp(16), 0);
        if (previous != null) {
            code.setText(previous.userCode());
            code.setSelection(code.length());
        }
        form.addView(code, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, dp(52)));

        TextView start = new TextView(activity);
        start.setText("Start chat");
        start.setGravity(Gravity.CENTER);
        start.setTextSize(TypedValue.COMPLEX_UNIT_SP, 16);
        start.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        start.setTextColor(Color.WHITE);
        start.setBackground(new RippleDrawable(ColorStateList.valueOf(0x33FFFFFF), rounded(R.color.acfl_brand, 0, 26), null));
        start.setClickable(true);
        start.setFocusable(true);
        LinearLayout.LayoutParams startParams = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, dp(52));
        startParams.topMargin = dp(24);
        form.addView(start, startParams);
        start.setOnClickListener(v -> {
            try {
                DevIdentity identity = new DevIdentity(tenant.key(), tenant.name(), code.getText().toString().trim(),
                        DevIdentity.ROLES.get(role.getSelectedItemPosition()), null);
                dialog.dismiss();
                chosen.chosen(identity);
            } catch (IllegalArgumentException e) {
                code.setError(e.getMessage());
            }
        });

        dialog.setContentView(frame("Another user", tenant.name(), form));
        dialog.getWindow().setSoftInputMode(WindowManager.LayoutParams.SOFT_INPUT_ADJUST_RESIZE);
        open(dialog);
    }

    // ---- views ----

    /** Shows the sheet full width at the bottom. (A dialog's width only holds when set after show().) */
    private static void open(AppCompatDialog dialog) {
        dialog.show();
        dialog.getWindow().setLayout(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
    }

    private AppCompatDialog sheet() {
        AppCompatDialog dialog = new AppCompatDialog(activity, R.style.ThemeOverlay_AcflApp_Sheet);
        dialog.setCanceledOnTouchOutside(true);
        Window window = dialog.getWindow();
        window.setBackgroundDrawable(new ColorDrawable(Color.TRANSPARENT));
        window.setGravity(Gravity.BOTTOM);
        window.setWindowAnimations(android.R.style.Animation_InputMethod); // slides up from the bottom
        window.setNavigationBarColor(color(R.color.acfl_card)); // the sheet runs on under the gesture bar
        return dialog;
    }

    /** The sheet: a handle, a title and subtitle, then the content (which scrolls when the sheet is full). */
    private View frame(String title, String subtitle, View content) {
        LinearLayout sheet = new LinearLayout(activity);
        sheet.setOrientation(LinearLayout.VERTICAL);
        GradientDrawable background = new GradientDrawable();
        background.setColor(color(R.color.acfl_card));
        float r = dp(24);
        background.setCornerRadii(new float[] {r, r, r, r, 0, 0, 0, 0});
        sheet.setBackground(background);
        int bottom = dp(16);
        sheet.setPadding(0, dp(10), 0, bottom);
        // Clear of the gesture bar.
        ViewCompat.setOnApplyWindowInsetsListener(sheet, (v, insets) -> {
            Insets bars = insets.getInsets(WindowInsetsCompat.Type.navigationBars());
            v.setPadding(0, dp(10), 0, bottom + bars.bottom);
            return insets;
        });

        View handle = new View(activity);
        handle.setBackground(rounded(R.color.acfl_handle, 0, 2));
        LinearLayout.LayoutParams handleParams = new LinearLayout.LayoutParams(dp(36), dp(4));
        handleParams.gravity = Gravity.CENTER_HORIZONTAL;
        handleParams.bottomMargin = dp(14);
        sheet.addView(handle, handleParams);

        TextView heading = text(title, 20, R.color.acfl_text);
        heading.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        heading.setPadding(dp(20), 0, dp(20), 0);
        sheet.addView(heading);
        if (subtitle != null && !subtitle.isEmpty()) {
            TextView sub = text(subtitle, 14, R.color.acfl_muted);
            sub.setPadding(dp(20), dp(2), dp(20), 0);
            sheet.addView(sub);
        }
        View gap = new View(activity);
        sheet.addView(gap, new LinearLayout.LayoutParams(1, dp(8)));
        sheet.addView(content, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT));
        return sheet;
    }

    private View userRow(DevIdentity identity, boolean current, View.OnClickListener click) {
        String subtitle = identity.userCode() + (identity.label() == null || identity.label().contains(identity.userCode()) ? "" : " · " + identity.label());
        return row(identity.role(), 0, DevIdentity.roleName(identity.role()), subtitle, current, click);
    }

    /** A row: a badge (the role code, or an icon), the title and subtitle, and a tick (current) or an arrow. */
    private View row(String badgeText, int badgeIcon, String title, String subtitle, boolean current, View.OnClickListener click) {
        LinearLayout row = new LinearLayout(activity);
        row.setOrientation(LinearLayout.HORIZONTAL);
        row.setGravity(Gravity.CENTER_VERTICAL);
        row.setMinimumHeight(dp(68));
        row.setPadding(dp(20), dp(10), dp(16), dp(10));
        TypedValue ripple = new TypedValue();
        activity.getTheme().resolveAttribute(android.R.attr.selectableItemBackground, ripple, true);
        row.setBackgroundResource(ripple.resourceId);
        row.setClickable(true);
        row.setFocusable(true);
        row.setOnClickListener(click);

        View badge;
        if (badgeText != null) {
            TextView code = text(badgeText, badgeText.length() > 4 ? 10 : 13, R.color.acfl_link);
            code.setTypeface(Typeface.create("sans-serif-medium", Typeface.BOLD));
            code.setGravity(Gravity.CENTER);
            code.setMaxLines(1);
            badge = code;
        } else {
            ImageView icon = new ImageView(activity);
            icon.setImageResource(badgeIcon);
            icon.setImageTintList(ColorStateList.valueOf(color(R.color.acfl_link)));
            icon.setPadding(dp(11), dp(11), dp(11), dp(11));
            badge = icon;
        }
        badge.setBackground(rounded(R.color.acfl_brand_soft, 0, 12));
        badge.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        row.addView(badge, new LinearLayout.LayoutParams(dp(44), dp(44)));

        LinearLayout texts = new LinearLayout(activity);
        texts.setOrientation(LinearLayout.VERTICAL);
        texts.setPadding(dp(14), 0, dp(8), 0);
        TextView name = text(title, 16, R.color.acfl_text);
        name.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        texts.addView(name);
        if (subtitle != null && !subtitle.isEmpty()) {
            TextView sub = text(subtitle, 13, R.color.acfl_muted);
            sub.setPadding(0, dp(2), 0, 0);
            texts.addView(sub);
        }
        row.addView(texts, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1));

        ImageView end = new ImageView(activity);
        end.setImageResource(current ? R.drawable.ic_check : R.drawable.ic_chevron_right);
        end.setImageTintList(ColorStateList.valueOf(color(current ? R.color.acfl_link : R.color.acfl_muted)));
        end.setImportantForAccessibility(View.IMPORTANT_FOR_ACCESSIBILITY_NO);
        row.addView(end, new LinearLayout.LayoutParams(dp(22), dp(22)));

        row.setContentDescription(title + (subtitle == null ? "" : ", " + subtitle) + (current ? ", current" : ""));
        return row;
    }

    private TextView section(String label) {
        TextView view = text(label, 11, R.color.acfl_muted);
        view.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        view.setLetterSpacing(0.06f);
        view.setPadding(dp(20), dp(14), dp(20), dp(4));
        return view;
    }

    private TextView fieldLabel(String label) {
        TextView view = text(label, 13, R.color.acfl_muted);
        view.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        view.setPadding(dp(2), dp(16), 0, dp(6));
        return view;
    }

    /** A field with a down arrow at its end, so it reads as a choice. */
    private android.graphics.drawable.LayerDrawable dropdown() {
        android.graphics.drawable.Drawable arrow = ContextCompat.getDrawable(activity, R.drawable.ic_expand).mutate();
        arrow.setTint(color(R.color.acfl_muted));
        android.graphics.drawable.LayerDrawable layers = new android.graphics.drawable.LayerDrawable(
                new android.graphics.drawable.Drawable[] {field(), arrow});
        layers.setLayerGravity(1, Gravity.CENTER_VERTICAL | Gravity.END);
        layers.setLayerSize(1, dp(24), dp(24));
        layers.setLayerInsetEnd(1, dp(14));
        return layers;
    }

    private GradientDrawable field() {
        return rounded(R.color.acfl_canvas, R.color.acfl_border, 14);
    }

    private TextView text(String value, int sp, int colorRes) {
        TextView view = new TextView(activity);
        view.setText(value);
        view.setTextSize(TypedValue.COMPLEX_UNIT_SP, sp);
        view.setTextColor(color(colorRes));
        return view;
    }

    private GradientDrawable rounded(int fillRes, int strokeRes, int radiusDp) {
        GradientDrawable shape = new GradientDrawable();
        shape.setColor(color(fillRes));
        if (strokeRes != 0) {
            shape.setStroke(dp(1), color(strokeRes));
        }
        shape.setCornerRadius(dp(radiusDp));
        return shape;
    }

    private int color(int res) {
        return ContextCompat.getColor(activity, res);
    }

    private int dp(int value) {
        return Math.round(value * density);
    }
}
