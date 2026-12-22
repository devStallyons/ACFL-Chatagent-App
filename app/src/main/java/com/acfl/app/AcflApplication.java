package com.acfl.app;

import android.app.Application;
import com.acfl.app.dev.DevRelayAuth;
import com.colorfly.chat.ColorflyChat;

/** Sets up the chat widget when the app starts, so it also works after Android restarted the app. */
public final class AcflApplication extends Application {

    @Override
    public void onCreate() {
        super.onCreate();
        if (BuildConfig.DEBUG) {
            // Development: the Colorfly test relay, signed in with the portal login of local.properties.
            DevRelayAuth auth = new DevRelayAuth(BuildConfig.DEV_SERVER, BuildConfig.DEV_TENANT, BuildConfig.DEV_EMAIL, BuildConfig.DEV_PASSWORD);
            ColorflyChat.init(this, new ColorflyChat.Config(auth.baseUrl(), auth));
        }
        // In the client's app: after its own sign-in,
        //   ColorflyChat.init(this, new ColorflyChat.Config("https://<client backend>/colorfly",
        //           () -> Map.of("Authorization", "Bearer " + token)));
    }
}
