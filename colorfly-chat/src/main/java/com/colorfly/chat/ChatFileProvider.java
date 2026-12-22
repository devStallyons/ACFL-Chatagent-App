package com.colorfly.chat;

import androidx.core.content.FileProvider;

/** Shares downloaded answer files with the app that opens them. Its own class, so it never clashes with the host's. */
public final class ChatFileProvider extends FileProvider {
    public ChatFileProvider() {
        super(R.xml.colorfly_chat_file_paths);
    }
}
