package com.colorfly.chat.core;

import java.util.List;

/** One part of a chat message: text, figures, a table, bars, a note, a question back to the user, a file, ... */
public interface Block {

    /** Text that streams in; the agent may send more than one per answer. */
    final class Text implements Block {
        private final String messageId;
        private final StringBuilder text = new StringBuilder();

        public Text(String messageId, String text) {
            this.messageId = messageId;
            this.text.append(text);
        }

        public String messageId() {
            return messageId;
        }

        public String text() {
            return text.toString();
        }

        void append(String delta) {
            text.append(delta);
        }
    }

    /** How the agent understood the question, and the newest data date. asOf may be null. */
    record Interpretation(String text, String asOf) implements Block {
    }

    record Figure(String label, String value) {
    }

    /** One row of measures, shown as large figures. */
    record Figures(List<Figure> items) implements Block {
    }

    record Table(String caption, List<String> columns, boolean[] numeric, List<List<String>> rows) implements Block {
    }

    /** share is the bar length in percent of the largest value. */
    record Bar(String label, String value, double share) {
    }

    record Bars(String caption, String alt, List<Bar> items) implements Block {
    }

    record Note(boolean warning, String text) implements Block {
    }

    record Error(String text) implements Block {
    }

    record Option(String id, String label) {
    }

    /** The agent asks back. Once answered, its buttons go away. */
    final class Clarification implements Block {
        private final String clarificationId;
        private final String question;
        private final List<Option> options;
        private final boolean allowFreeText;
        private boolean answered;

        public Clarification(String clarificationId, String question, List<Option> options, boolean allowFreeText) {
            this.clarificationId = clarificationId;
            this.question = question;
            this.options = options;
            this.allowFreeText = allowFreeText;
        }

        public String clarificationId() {
            return clarificationId;
        }

        public String question() {
            return question;
        }

        public List<Option> options() {
            return options;
        }

        public boolean allowFreeText() {
            return allowFreeText;
        }

        public boolean answered() {
            return answered;
        }

        public void markAnswered() {
            answered = true;
        }
    }

    record File(String fileId, String fileName, String detail, boolean expired) implements Block {
    }

    /** A proposed send (for example a report on WhatsApp) that waits for Approve or Reject. */
    record Confirmation(String confirmationId, String summary, String channel, String recipient, String detail, String expiresAt)
            implements Block {
    }
}
