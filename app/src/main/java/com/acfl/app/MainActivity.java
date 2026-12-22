package com.acfl.app;

import android.content.res.Configuration;
import android.os.Bundle;
import android.util.TypedValue;
import android.view.View;
import android.widget.TextView;

import androidx.appcompat.app.AppCompatActivity;
import androidx.core.graphics.Insets;
import androidx.core.splashscreen.SplashScreen;
import androidx.core.view.ViewCompat;
import androidx.core.view.WindowCompat;
import androidx.core.view.WindowInsetsCompat;
import androidx.core.view.WindowInsetsControllerCompat;

import com.acfl.app.dev.DevIdentity;
import com.acfl.app.dev.IdentityPicker;
import com.colorfly.chat.ColorflyChat;

import java.util.Calendar;

/** The sample host app's home screen: stands in for the client's own app, with the chat widget added to it. */
public class MainActivity extends AppCompatActivity {

    private IdentityPicker picker;

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        // The start screen (Theme.AcflApp.Starting) until the first frame; then the normal theme.
        SplashScreen.installSplashScreen(this);
        super.onCreate(savedInstanceState);
        WindowCompat.setDecorFitsSystemWindows(getWindow(), false);
        setContentView(R.layout.activity_main);

        // Dark status and gesture bar icons on the light page; light ones in dark mode.
        boolean night = (getResources().getConfiguration().uiMode & Configuration.UI_MODE_NIGHT_MASK) == Configuration.UI_MODE_NIGHT_YES;
        WindowInsetsControllerCompat systemBars = WindowCompat.getInsetsController(getWindow(), getWindow().getDecorView());
        systemBars.setAppearanceLightStatusBars(!night);
        systemBars.setAppearanceLightNavigationBars(!night);

        // Keep the content clear of the status bar, the gesture bar and any camera cut-out.
        View scroll = findViewById(R.id.home_scroll);
        int top = scroll.getPaddingTop();
        int bottom = scroll.getPaddingBottom();
        ViewCompat.setOnApplyWindowInsetsListener(scroll, (v, insets) -> {
            Insets edges = insets.getInsets(WindowInsetsCompat.Type.systemBars() | WindowInsetsCompat.Type.displayCutout());
            v.setPadding(edges.left, top + edges.top, edges.right, bottom + edges.bottom);
            return insets;
        });

        ((TextView) findViewById(R.id.home_greeting)).setText(greeting());

        if (BuildConfig.DEBUG && !AcflApplication.signsIn()) {
            // Development: ask which user (role) to chat as before the chat opens.
            picker = new IdentityPicker(this, BuildConfig.DEV_PICKER_SERVER, BuildConfig.DEV_TENANT, BuildConfig.DEV_USERS);
            findViewById(R.id.home_identity).setVisibility(View.VISIBLE);
            findViewById(R.id.home_identity_change).setOnClickListener(v -> picker.show());
        }

        // The chat widget: a round button in the bottom corner that opens the assistant.
        View chat = ColorflyChat.addFloatingButton(this);
        chat.setOnClickListener(v -> openAssistant());
        findViewById(R.id.home_open).setOnClickListener(v -> openAssistant());
    }

    @Override
    protected void onResume() {
        super.onResume();
        if (picker != null) {
            showIdentity(); // the user may have changed in the picker
        }
    }

    private void openAssistant() {
        if (picker != null) {
            picker.show();
        } else {
            ColorflyChat.open(this);
        }
    }

    private void showIdentity() {
        DevIdentity identity = IdentityPicker.saved(this);
        TextView name = findViewById(R.id.home_identity_name);
        TextView detail = findViewById(R.id.home_identity_detail);
        TextView change = findViewById(R.id.home_identity_change);
        TextView badge = findViewById(R.id.home_identity_badge);
        if (identity == null) {
            badge.setText("?");
            name.setText(R.string.home_no_user);
            detail.setText(R.string.home_no_user_hint);
            change.setText(R.string.home_choose);
        } else {
            badge.setText(identity.role());
            badge.setTextSize(TypedValue.COMPLEX_UNIT_SP, identity.role().length() > 4 ? 10 : 13);
            name.setText(DevIdentity.roleName(identity.role()));
            detail.setText(identity.tenantName().isEmpty() ? identity.userCode() : identity.userCode() + " · " + identity.tenantName());
            change.setText(R.string.home_change);
        }
    }

    private static int greeting() {
        int hour = Calendar.getInstance().get(Calendar.HOUR_OF_DAY);
        if (hour < 12) {
            return R.string.home_morning;
        }
        return hour < 17 ? R.string.home_afternoon : R.string.home_evening;
    }
}
