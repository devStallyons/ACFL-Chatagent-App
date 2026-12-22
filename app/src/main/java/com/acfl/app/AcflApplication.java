package com.acfl.app;

import android.app.Application;
import com.acfl.app.dev.DevIdentity;
import com.acfl.app.dev.DevRelayAuth;
import com.acfl.app.dev.IdentityPicker;
import com.colorfly.chat.ColorflyChat;

/** Sets up the chat widget when the app starts, so it also works after Android restarted the app. */
public final class AcflApplication extends Application {

    @Override
    public void onCreate() {
        super.onCreate();
        if (BuildConfig.DEBUG) {
            if (signsIn()) {
                // Development: the Colorfly test relay, signed in with the portal login of local.properties.
                DevRelayAuth auth = new DevRelayAuth(BuildConfig.DEV_SERVER, BuildConfig.DEV_TENANT, BuildConfig.DEV_EMAIL, BuildConfig.DEV_PASSWORD);
                ColorflyChat.init(this, new ColorflyChat.Config(auth.baseUrl(), auth));
            } else {
                // Development without a login: the chat button asks which user to chat as (MainActivity).
                DevIdentity last = IdentityPicker.saved(this);
                if (last != null) {
                    IdentityPicker.apply(this, BuildConfig.DEV_PICKER_SERVER, last);
                }
            }
        }
        // In the client's app: after its own sign-in,
        //   ColorflyChat.init(this, new ColorflyChat.Config("https://<client backend>/colorfly",
        //           () -> Map.of("Authorization", "Bearer " + token)));
    }

    /** True when local.properties (or -P) gives a portal login for the dev relay. */
    static boolean signsIn() {
        return !BuildConfig.DEV_EMAIL.isEmpty();
    }
}
