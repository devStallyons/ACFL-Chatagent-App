package com.colorfly.chat.net;

/** A call to the chat server failed. status is 0 when the server could not be reached. The message is for the user. */
public final class AgentException extends Exception {

    private final int status;
    private final String code;

    public AgentException(int status, String code, String message) {
        super(message);
        this.status = status;
        this.code = code;
    }

    public int status() {
        return status;
    }

    public String code() {
        return code;
    }
}
