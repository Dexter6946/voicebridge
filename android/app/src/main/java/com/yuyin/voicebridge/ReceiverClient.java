package com.yuyin.voicebridge;

import org.json.JSONException;
import org.json.JSONObject;

import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.HttpURLConnection;
import java.net.Proxy;
import java.net.URL;
import java.nio.charset.StandardCharsets;
import java.util.Locale;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/** Synchronous client for the trusted-LAN VoiceBridge protocol. Call it off the UI thread. */
public final class ReceiverClient {
    public static final int DEFAULT_PORT = 43821;
    public static final int MAX_TEXT = 8_000;
    public static final int MAX_PCM = 60 * 16_000 * 2;

    private static final Pattern ADDRESS = Pattern.compile("(\\d{1,3}(?:\\.\\d{1,3}){3})(?::(\\d{1,5}))?");
    private static final Pattern PAIRING_CODE = Pattern.compile("(?:[0-9]{6}|[0-9A-F]{12})");
    private static final Pattern REQUEST_ID = Pattern.compile("[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}");
    private static final int MAX_RESPONSE_BYTES = 128 * 1024;

    public static final class Failure extends IOException {
        public final int status;

        public Failure(String message, int status) {
            super(message);
            this.status = status;
        }
    }

    private final String address;
    private final String code;
    private volatile boolean transcriptionAvailable;

    public ReceiverClient(String address, String code) {
        this.address = normalizeAddress(address);
        this.code = normalizeCode(code);
    }

    public String address() {
        return address;
    }

    public String code() {
        return code;
    }

    public boolean check() throws IOException {
        JSONObject reply = request("/v1/status", null, null);
        // Existing Windows receivers support PCM and predate the optional capability field.
        transcriptionAvailable = reply.optBoolean("supportsTranscription", true);
        return reply.optBoolean("supportsSubmit", false);
    }

    public boolean supportsTranscription() {
        return transcriptionAvailable;
    }

    public void send(String id, String text, boolean submit) throws IOException {
        if (id == null || !REQUEST_ID.matcher(id).matches()) {
            throw new Failure("发送编号无效，请重新打开草稿。", 400);
        }
        if (text == null || text.trim().isEmpty() || text.length() > MAX_TEXT) {
            throw new Failure("请输入 1 到 8000 个字符。", 400);
        }
        byte[] payload;
        try {
            payload = new JSONObject().put("id", id).put("text", text).toString().getBytes(StandardCharsets.UTF_8);
        } catch (JSONException e) {
            throw new Failure("无法读取草稿。", 400);
        }
        JSONObject reply = request(submit ? "/v1/dictation/submit" : "/v1/dictation",
                payload, "application/json");
        if (submit && !reply.optBoolean("submitted", false)) {
            throw new Failure("未收到提交确认，请先核对电脑上的聊天窗口。", 0);
        }
    }

    public String transcribe(byte[] pcm) throws IOException {
        if (pcm == null || pcm.length == 0 || pcm.length > MAX_PCM || pcm.length % 2 != 0) {
            throw new Failure("录音需为 16 kHz 单声道音频，每次最长 60 秒。", 400);
        }
        JSONObject reply = request("/v1/transcribe", pcm, "application/octet-stream");
        Object text = reply.opt("text");
        if (!(text instanceof String)) {
            throw new Failure("电脑接收端没有返回识别结果。", 0);
        }
        return ((String) text).trim();
    }

    public static String normalizeAddress(String value) {
        String candidate = value == null ? "" : value.trim();
        candidate = candidate.replaceFirst("(?i)^http://", "").replaceFirst("/$", "");
        Matcher match = ADDRESS.matcher(candidate);
        if (!match.matches()) {
            throw new IllegalArgumentException("请输入电脑显示的 IPv4 地址，可带端口。");
        }
        String ip = match.group(1);
        String[] parts = ip.split("\\.");
        for (String part : parts) {
            int octet = Integer.parseInt(part);
            if (octet > 255 || !Integer.toString(octet).equals(part)) {
                throw new IllegalArgumentException("电脑地址格式有误。");
            }
        }
        int first = Integer.parseInt(parts[0]);
        int second = Integer.parseInt(parts[1]);
        boolean local = first == 10 || first == 127 || first == 192 && second == 168
                || first == 172 && second >= 16 && second <= 31 || first == 169 && second == 254;
        if (!local) {
            throw new IllegalArgumentException("请输入电脑在本地网络中的 IPv4 地址。");
        }
        String portPart = match.group(2);
        int port = portPart == null ? DEFAULT_PORT : Integer.parseInt(portPart);
        if (port < 1 || port > 65_535) {
            throw new IllegalArgumentException("电脑端口应在 1 到 65535 之间。");
        }
        return ip + ":" + port;
    }

    public static String normalizeCode(String value) {
        String code = value == null ? "" : value.replaceAll("[\\s-]", "").toUpperCase(Locale.ROOT);
        if (!PAIRING_CODE.matcher(code).matches()) {
            throw new IllegalArgumentException("请输入电脑显示的 6 位数字配对码。");
        }
        return code;
    }

    private JSONObject request(String path, byte[] body, String mediaType) throws IOException {
        URL url = new URL("http://" + address + path);
        HttpURLConnection connection = (HttpURLConnection) url.openConnection(Proxy.NO_PROXY);
        try {
            connection.setInstanceFollowRedirects(false);
            connection.setUseCaches(false);
            connection.setConnectTimeout(4_000);
            connection.setReadTimeout("/v1/transcribe".equals(path) ? 70_000 : 8_000);
            connection.setRequestMethod(body == null ? "GET" : "POST");
            connection.setRequestProperty("Authorization", "Bearer " + code);
            connection.setRequestProperty("Accept", "application/json");
            if (body != null) {
                connection.setDoOutput(true);
                connection.setRequestProperty("Content-Type", mediaType);
                connection.setFixedLengthStreamingMode(body.length);
                try (OutputStream output = connection.getOutputStream()) {
                    output.write(body);
                }
            }
            int status = connection.getResponseCode();
            try (InputStream response = status >= 400 ? connection.getErrorStream() : connection.getInputStream()) {
                JSONObject reply = readReply(response);
                boolean ok = (Boolean) reply.opt("ok");
                if (status == 200 && ok) {
                    return reply;
                }
                Object message = reply.opt("error");
                throw new Failure(message instanceof String && !((String) message).isEmpty()
                        ? (String) message : "电脑接收失败，请重试。", status >= 400 ? status : 0);
            }
        } catch (Failure failure) {
            throw failure;
        } catch (IOException error) {
            throw new Failure("电脑未应答，请检查接收端地址和两端的 Wi-Fi 连接。", 0);
        } finally {
            connection.disconnect();
        }
    }

    private static JSONObject readReply(InputStream response) throws IOException {
        if (response != null) {
            byte[] buffer = new byte[4_096];
            ByteArrayOutputStream content = new ByteArrayOutputStream();
            for (int count; (count = response.read(buffer)) != -1; ) {
                if (content.size() + count > MAX_RESPONSE_BYTES) {
                    throw new Failure("电脑接收端返回的内容过长。", 0);
                }
                content.write(buffer, 0, count);
            }
            try {
                JSONObject reply = new JSONObject(content.toString(StandardCharsets.UTF_8.name()));
                if (reply.opt("ok") instanceof Boolean) {
                    return reply;
                }
            } catch (JSONException ignored) {
                // A malformed response cannot establish whether a write took place.
            }
        }
        throw new Failure("电脑接收端没有返回有效响应。", 0);
    }
}
