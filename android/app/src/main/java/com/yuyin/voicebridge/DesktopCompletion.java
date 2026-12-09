package com.yuyin.voicebridge;

import org.json.JSONObject;

import java.text.Normalizer;
import java.util.Arrays;
import java.util.List;
import java.util.Locale;
import java.util.Objects;
import java.util.regex.Pattern;

final class DesktopCompletion {
    private static final int TOKEN_LIMIT = 160;
    private static final Pattern OTHER_THAN_LETTERS_OR_DIGITS = Pattern.compile("[^\\p{L}\\p{N}]");
    private static final List<String> CODEX_PLACEHOLDERS = Arrays.asList(
            "和codex一起工作", "与codex一起工作", "workwithcodex",
            "askcodexanything", "askcodex", "给codex发消息");

    final String text, token;

    private DesktopCompletion(String text, String token) {
        this.text = text;
        this.token = token;
    }

    static DesktopCompletion fromReply(JSONObject reply) {
        Object suggestion = reply.opt("suggestion");
        Object token = reply.opt("completionToken");
        if (!Boolean.TRUE.equals(reply.opt("scoped")) || !(suggestion instanceof String)
                || !(token instanceof String) || !validToken((String) token)) return null;
        String raw = (String) suggestion;
        if (raw.length() > ReceiverClient.MAX_TEXT) return null;
        String text = raw.trim();
        String comparable = OTHER_THAN_LETTERS_OR_DIGITS.matcher(
                Normalizer.normalize(text, Normalizer.Form.NFKC).toLowerCase(Locale.ROOT)).replaceAll("");
        return text.isEmpty() || CODEX_PLACEHOLDERS.contains(comparable)
                ? null : new DesktopCompletion(text, (String) token);
    }

    static boolean validToken(String token) {
        return token != null && !token.isEmpty() && token.length() <= TOKEN_LIMIT;
    }

    static final class Origin {
        final String address, code, token;

        Origin(String address, String code, String token) {
            this.address = address;
            this.code = code;
            this.token = token;
        }

        boolean belongsTo(String receiverAddress, String receiverCode) {
            return Objects.equals(address, receiverAddress) && Objects.equals(code, receiverCode);
        }

        @Override
        public boolean equals(Object other) {
            if (!(other instanceof Origin)) return false;
            Origin origin = (Origin) other;
            return belongsTo(origin.address, origin.code) && Objects.equals(token, origin.token);
        }

        @Override
        public int hashCode() {
            return Objects.hash(address, code, token);
        }
    }
}
