package com.acfl.app;

import android.os.Bundle;

import androidx.appcompat.app.AppCompatActivity;

import com.colorfly.chat.ColorflyChat;

public class MainActivity extends AppCompatActivity {

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        setContentView(R.layout.activity_main);

        // The chat widget: a round button in the bottom corner that opens the assistant.
        ColorflyChat.addFloatingButton(this);
    }
}
