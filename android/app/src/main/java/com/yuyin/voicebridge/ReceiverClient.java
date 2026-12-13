package com.yuyin.voicebridge;

import org.json.JSONException;
import org.json.JSONArray;
import org.json.JSONObject;

import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.HttpURLConnection;
import java.net.Proxy;
import java.net.URL;
import java.net.URLEncoder;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Collections;
import java.util.EnumSet;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Locale;
import java.util.Set;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

/** Synchronous client for the trusted-LAN VoiceBridge protocol. Call it off the UI thread. */
public final class ReceiverClient {
    public static final int DEFAULT_PORT = 43821;
    public static final int MAX_TEXT = 8_000;
    public static final int MAX_PCM = PcmSpeechSegments.REQUEST_LIMIT;
    static final int TASK_DELETION_BATCH_SIZE = 32;

    private static final Pattern ADDRESS = Pattern.compile("(\\d{1,3}(?:\\.\\d{1,3}){3})(?::(\\d{1,5}))?");
    private static final Pattern PAIRING_CODE = Pattern.compile("(?:[0-9]{6}|[0-9A-F]{12})");
    private static final Pattern REQUEST_ID = Pattern.compile("[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}");
    private static final Pattern TASK_ID = Pattern.compile("([a-z]+):([A-Za-z0-9][A-Za-z0-9:_-]{0,159})");
    private static final int MAX_RESPONSE_BYTES = 128 * 1024;

    public static final class Failure extends IOException {
        public final int status;
        final String errorCode, taskId, projectId, projectTitle;
        final boolean projectScopeKnown;

        public Failure(String message, int status) {
            this(message, status, null);
        }

        private Failure(String message, int status, JSONObject reply) {
            super(message);
            this.status = status;
            errorCode = optionalText(reply, "errorCode");
            taskId = optionalText(reply, "taskId");
            projectId = optionalText(reply, "projectId");
            projectTitle = optionalText(reply, "projectTitle");
            projectScopeKnown = reply != null && Boolean.TRUE.equals(reply.opt("projectScopeKnown"));
        }
    }

    private final String address;
    private final String code;
    private volatile boolean transcriptionAvailable;
    private volatile boolean tasksAvailable;
    private volatile boolean completionAvailable;
    private volatile boolean taskPresenceAvailable;

    enum TaskProvider {
        CODEX("codex", "Codex", R.id.tasksCodex, R.id.agentToggleCodex, false),
        WORKBUDDY("workbuddy", "WorkBuddy", R.id.tasksWorkBuddy, R.id.agentToggleWorkBuddy, false),
        DEEPSEEK("deepseek", "DeepSeek Harness", R.id.tasksDeepSeek, R.id.agentToggleDeepSeek, false),
        ZCODE("zcode", "ZCode", R.id.tasksZCode, R.id.agentToggleZCode, false),
        CLAUDE("claude", "Claude Code", R.id.tasksClaude, R.id.agentToggleClaude, false),
        CURSOR("cursor", "Cursor", R.id.tasksCursor, R.id.agentToggleCursor, true),
        OPENCODE("opencode", "OpenCode", R.id.tasksOpenCode, R.id.agentToggleOpenCode, false),
        TRAE("trae", "TRAE", R.id.tasksTrae, R.id.agentToggleTrae, false),
        ANTIGRAVITY("antigravity", "Antigravity", R.id.tasksAntigravity, R.id.agentToggleAntigravity, true),
        KIMI("kimi", "Kimi Code", R.id.tasksKimi, R.id.agentToggleKimi, false),
        QWEN("qwen", "Qwen Code", R.id.tasksQwen, R.id.agentToggleQwen, false),
        DOUBAOWORK("doubaowork", "豆包工作", R.id.tasksDoubaoWork, R.id.agentToggleDoubaoWork, false);

        final String key, title;
        final int tabId, toggleId;
        final boolean foregroundOnly;

        TaskProvider(String key, String title, int tabId, int toggleId, boolean foregroundOnly) {
            this.key = key;
            this.title = title;
            this.tabId = tabId;
            this.toggleId = toggleId;
            this.foregroundOnly = foregroundOnly;
        }

        static TaskProvider fromKey(String key) {
            for (TaskProvider provider : ReleasedAgents.providers()) {
                if (provider.key.equals(key)) return provider;
            }
            return null;
        }

        boolean hasDesktopSessions() {
            return this == CLAUDE || this == OPENCODE || this == QWEN || this == KIMI
                    || this == TRAE || this == DOUBAOWORK;
        }

        static TaskProvider forTaskId(String taskId) {
            if (taskId == null) return null;
            Matcher match = TASK_ID.matcher(taskId);
            if (!match.matches()) return null;
            TaskProvider provider = fromKey(match.group(1));
            if (provider == null || provider.foregroundOnly && !"foreground".equals(match.group(2))) return null;
            if ((provider == TRAE || provider == DOUBAOWORK) && !"foreground".equals(match.group(2))
                    && !match.group(2).matches("dt_[0-9a-f]{32}")) return null;
            if (provider == CLAUDE && !"foreground".equals(match.group(2)) &&
                    (!match.group(2).matches("local_[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}") ||
                            "local_00000000-0000-0000-0000-000000000000".equals(match.group(2)))) return null;
            return provider;
        }
    }

    static final class Task {
        final String id, title, status, projectId, projectTitle;
        final long updatedAt;
        final boolean canSend;

        Task(JSONObject data) {
            id = data.optString("id", "");
            title = data.optString("title", "");
            status = data.optString("status", "");
            projectId = optionalText(data, "projectId");
            projectTitle = optionalText(data, "projectTitle");
            updatedAt = data.optLong("updatedAt", 0);
            canSend = data.optBoolean("canSend");
        }
    }

    static final class TaskProject {
        final String id, title;

        TaskProject(String id, String title) {
            this.id = id;
            this.title = title;
        }
    }

    static final class TaskPage {
        final List<Task> tasks;
        final List<TaskProject> projects;
        final String nextCursor, source, unavailableTaskId, selectedStatus, windowNote;
        final boolean canCreateChat, agentRunning;

        TaskPage(List<Task> tasks, List<TaskProject> projects, String nextCursor, String source, boolean canCreateChat,
                String unavailableTaskId, boolean agentRunning) {
            this(tasks, projects, nextCursor, source, canCreateChat, unavailableTaskId, agentRunning, "", "");
        }

        TaskPage(List<Task> tasks, List<TaskProject> projects, String nextCursor, String source, boolean canCreateChat,
                String unavailableTaskId, boolean agentRunning, String selectedStatus, String windowNote) {
            this.tasks = tasks;
            this.projects = projects;
            this.nextCursor = nextCursor;
            this.source = source;
            this.canCreateChat = canCreateChat;
            this.unavailableTaskId = unavailableTaskId;
            this.agentRunning = agentRunning;
            this.selectedStatus = selectedStatus;
            this.windowNote = windowNote.length() > 240 ? windowNote.substring(0, 240) : windowNote;
        }
    }

    static final class CreatedChat {
        final String id, title;
        final boolean queued;

        CreatedChat(String id, String title, boolean queued) {
            this.id = id;
            this.title = title;
            this.queued = queued;
        }
    }

    private static String optionalText(JSONObject data, String key) {
        Object value = data == null ? null : data.opt(key);
        return value instanceof String ? (String) value : "";
    }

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
        tasksAvailable = reply.optBoolean("supportsTasks");
        completionAvailable = Boolean.TRUE.equals(reply.opt("supportsCompletion"))
                && Boolean.TRUE.equals(reply.opt("supportsScopedCompletionSubmit"));
        taskPresenceAvailable = reply.optJSONArray("runningAgents") != null;
        return reply.optBoolean("supportsSubmit", false);
    }

    void heartbeat() throws IOException {
        request("/v1/status", null, null);
    }

    public boolean supportsTranscription() {
        return transcriptionAvailable;
    }

    boolean supportsTasks() {
        return tasksAvailable;
    }

    boolean supportsTaskPresence() {
        return taskPresenceAvailable;
    }

    private static boolean supportsDesktopAgent(JSONObject status, TaskProvider provider) {
        if (!provider.hasDesktopSessions()) return true;
        if (!Boolean.TRUE.equals(status.opt("supportsDesktopSessionTargets"))) return false;
        // Windows 0.2.33 advertised one flag for just these two applications.
        if (!status.has("desktopSessionAgents")) return provider == TaskProvider.OPENCODE || provider == TaskProvider.QWEN;
        JSONArray enabled = status.optJSONArray("desktopSessionAgents");
        if (enabled == null) return false;
        for (int i = 0; i < enabled.length(); i++) {
            if (provider.key.equals(enabled.opt(i))) return true;
        }
        return false;
    }

    EnumSet<TaskProvider> runningAgents() throws IOException {
        JSONObject status = request("/v1/status", null, null);
        JSONArray running = status.optJSONArray("runningAgents");
        if (running == null) return null;
        EnumSet<TaskProvider> result = EnumSet.noneOf(TaskProvider.class);
        for (int i = 0; i < running.length(); i++) {
            Object key = running.opt(i);
            TaskProvider provider = key instanceof String ? TaskProvider.fromKey((String) key) : null;
            if (provider != null && supportsDesktopAgent(status, provider)) result.add(provider);
        }
        return result;
    }

    TaskPage listTasks(TaskProvider provider, String projectId, String cursor) throws IOException {
        return listTasks(provider, projectId, cursor, null);
    }

    TaskPage listTasks(TaskProvider provider, String projectId, String cursor, String selected) throws IOException {
        if (provider == null || !ReleasedAgents.providers().contains(provider)) {
            throw new Failure("此版本未开放该应用。", 400);
        }
        String path = "/v1/tasks?provider=" + provider.key;
        if (!projectId.isEmpty()) {
            path += "&project=" + URLEncoder.encode(projectId, StandardCharsets.UTF_8.name());
        }
        if (!cursor.isEmpty()) path += "&cursor=" + URLEncoder.encode(cursor, StandardCharsets.UTF_8.name());
        boolean checkSelection = cursor.isEmpty() && TaskProvider.forTaskId(selected) == provider;
        if (checkSelection) path += "&selected=" + URLEncoder.encode(selected, StandardCharsets.UTF_8.name());
        JSONObject reply = request(path, null, null);
        if (Boolean.FALSE.equals(reply.opt("agentRunning"))) {
            return new TaskPage(Collections.emptyList(), null, "", "", false, "", false);
        }
        String unavailable = checkSelection && selected.equals(optionalText(reply, "unavailableTaskId")) ? selected : "";
        JSONArray rows = reply.optJSONArray("tasks");
        List<Task> tasks = new ArrayList<>();
        if (rows != null) {
            for (int i = 0; i < rows.length(); i++) {
                JSONObject row = rows.optJSONObject(i);
                if (row == null) continue;
                Task task = new Task(row);
                if (TaskProvider.forTaskId(task.id) == provider
                        && !task.id.equals(unavailable)
                        && (projectId.isEmpty() || task.projectId.isEmpty() || projectId.equals(task.projectId))
                        && !task.title.isEmpty() && task.title.length() <= 241) tasks.add(task);
            }
        }
        if (provider.hasDesktopSessions() && !validDesktopPage(provider, optionalText(reply, "source"),
                Boolean.TRUE.equals(reply.opt("canCreateChat")),
                !tasks.isEmpty() && tasks.get(0).id.equals(provider.key + ":foreground") && tasks.get(0).canSend,
                projectId.isEmpty() && cursor.isEmpty())) {
            throw new Failure("请更新电脑接收端和桌面应用后刷新聊天列表。", 409);
        }
        JSONArray groups = reply.optJSONArray("projects");
        List<TaskProject> projects = null;
        if (groups != null) {
            projects = new ArrayList<>();
            for (int i = 0; i < groups.length(); i++) {
                JSONObject row = groups.optJSONObject(i);
                if (row == null) continue;
                String id = optionalText(row, "id");
                String title = optionalText(row, "title");
                if (!id.isEmpty() && !title.isEmpty()) projects.add(new TaskProject(id, title));
            }
        }
        JSONObject selection = checkSelection ? reply.optJSONObject("selectedTaskStatus") : null;
        String selectedStatus = selected != null && selected.equals(optionalText(selection, "id"))
                ? optionalText(selection, "status") : "";
        if (checkSelection && selectedStatus.isEmpty()) {
            for (Task task : tasks) {
                if (selected.equals(task.id)) {
                    selectedStatus = task.status;
                    break;
                }
            }
        }
        return new TaskPage(tasks, projects, optionalText(reply, "nextCursor"), optionalText(reply, "source"),
                Boolean.TRUE.equals(reply.opt("canCreateChat")), unavailable, true, selectedStatus, optionalText(reply, "windowNote"));
    }

    Set<String> readDeletedCodexTasks(List<String> taskIds) throws IOException {
        if (taskIds.isEmpty() || taskIds.size() > TASK_DELETION_BATCH_SIZE) {
            throw new IllegalArgumentException("待核对的聊天编号数量无效。");
        }
        List<String> keys = new ArrayList<>(taskIds.size());
        for (String id : taskIds) {
            if (TaskProvider.forTaskId(id) != TaskProvider.CODEX) {
                throw new IllegalArgumentException("待核对的聊天编号无效。");
            }
            keys.add(id.substring("codex:".length()));
        }
        JSONObject reply = request("/v1/tasks?checkDeleted=" + String.join(",", keys), null, null);
        JSONArray rows = reply.optJSONArray("deletedTaskIds");
        if (rows == null) return null; // Earlier receivers can return a normal task page for this query.
        Set<String> deleted = new LinkedHashSet<>();
        for (int i = 0; i < rows.length(); i++) {
            Object id = rows.opt(i);
            if (id instanceof String && taskIds.contains(id)) deleted.add((String) id);
        }
        return deleted;
    }

    boolean supportsCompletion() {
        return completionAvailable;
    }

    DesktopCompletion readDesktopCompletion() throws IOException {
        if (!supportsCompletion()) return null;
        return DesktopCompletion.fromReply(request("/v1/completion", null, null));
    }

    void submitDesktopCompletion(String id, String text, String token) throws IOException {
        if (!supportsCompletion() || !DesktopCompletion.validToken(token)) {
            throw new Failure("电脑接收端无法核对补全来源。草稿已保留。", 409);
        }
        final byte[] payload;
        try {
            payload = messageBody(id, text).put("completionToken", token)
                    .toString().getBytes(StandardCharsets.UTF_8);
        } catch (JSONException e) {
            throw new Failure("无法读取补全草稿。", 400);
        }
        JSONObject reply = request("/v1/completion/submit", payload, "application/json");
        if (!Boolean.TRUE.equals(reply.opt("submitted"))) {
            throw new Failure("未收到补全草稿的提交回执，请先在电脑核对原聊天。", 0);
        }
    }

    public void send(String id, String text, boolean submit) throws IOException {
        deliver(id, text, submit, null);
    }

    boolean sendTask(String id, String text, String taskId) throws IOException {
        TaskProvider provider = TaskProvider.forTaskId(taskId);
        if (provider == null) {
            throw new Failure("任务编号无效，请重新选择任务。", 400);
        }
        requireDesktopSessionSupport(provider);
        return deliver(id, text, true, taskId);
    }

    private void requireDesktopSessionSupport(TaskProvider provider) throws IOException {
        // A saved selection can outlive both the app process and the paired receiver version.
        if (!provider.hasDesktopSessions()) return;
        String reason = "请更新电脑接收端后再发送到该应用。";
        try {
            JSONObject status = request("/v1/status", null, null);
            if (supportsDesktopAgent(status, provider)) return;
            if (status.has("desktopSessionAgents")) reason = "请在电脑打开 " + provider.title + " 桌面版，加载完成后刷新。";
        } catch (IOException error) {
            if (error instanceof Failure && (((Failure) error).status == 401 || ((Failure) error).status == 429)) throw error;
            reason = "未能确认电脑接收端的聊天功能，请检查连接。";
        }
        // The only request made so far was a GET. Do not lock an editable draft
        // as an ambiguous creation. An unconfirmed earlier POST stays locked.
        throw new Failure(reason, 409, new JSONObject(Collections.singletonMap("errorCode", "new_chat_not_started")));
    }

    CreatedChat createChat(String id, String text, String provider, String projectId) throws IOException {
        TaskProvider requested = TaskProvider.fromKey(provider);
        if (requested == null) {
            throw new Failure("Agent 无效，请重新选择。", 400);
        }
        requireDesktopSessionSupport(requested);
        JSONObject reply;
        try {
            JSONObject body = messageBody(id, text).put("provider", provider);
            if (projectId != null) body.put("projectId", projectId);
            reply = request("/v1/tasks/new", body.toString().getBytes(StandardCharsets.UTF_8), "application/json");
        } catch (JSONException e) {
            throw new Failure("无法读取草稿。", 400);
        }
        String taskId = optionalText(reply, "taskId");
        String title = optionalText(reply, "title");
        if (!Boolean.TRUE.equals(reply.opt("accepted")) || TaskProvider.forTaskId(taskId) != requested || taskId.endsWith(":foreground")
                || title.trim().isEmpty() || title.length() > 241) {
            throw new Failure("未收到新聊天回执，请先在电脑核对。", 0);
        }
        return new CreatedChat(taskId, title, reply.optBoolean("queued"));
    }

    private JSONObject messageBody(String id, String text) throws Failure, JSONException {
        if (id == null || !REQUEST_ID.matcher(id).matches()) {
            throw new Failure("发送编号无效，请重新打开草稿。", 400);
        }
        if (text == null || text.trim().isEmpty() || text.length() > MAX_TEXT) {
            throw new Failure("请输入 1 到 8000 个字符。", 400);
        }
        return new JSONObject().put("id", id).put("text", text);
    }

    static boolean validDesktopPage(TaskProvider provider, String source, boolean canCreate, boolean currentEnabled, boolean firstPage) {
        if (provider == TaskProvider.TRAE || provider == TaskProvider.DOUBAOWORK) {
            return "desktopTasks".equals(source) && canCreate;
        }
        return !"desktopTasks".equals(source) && !"foreground".equals(source) && (!firstPage || (canCreate && currentEnabled));
    }

    static boolean validTaskReceipt(String requested, String confirmed) {
        TaskProvider provider = TaskProvider.forTaskId(requested);
        if (provider == null) return false;
        if (!provider.hasDesktopSessions()) return true;
        if (TaskProvider.forTaskId(confirmed) != provider) return false;
        if (!requested.endsWith(":foreground")) return requested.equals(confirmed);
        if (provider == TaskProvider.TRAE || provider == TaskProvider.DOUBAOWORK || provider == TaskProvider.CLAUDE) {
            return !requested.equals(confirmed);
        }
        if (provider == TaskProvider.KIMI) return confirmed.matches("kimi:session_[A-Za-z0-9_-]{1,120}");
        return requested.equals(confirmed) ||
                (provider == TaskProvider.OPENCODE && confirmed.startsWith("opencode:ses_"));
    }

    private boolean deliver(String id, String text, boolean submit, String taskId) throws IOException {
        byte[] payload;
        try {
            JSONObject body = messageBody(id, text);
            if (taskId != null) body.put("taskId", taskId);
            payload = body.toString().getBytes(StandardCharsets.UTF_8);
        } catch (JSONException e) {
            throw new Failure("无法读取草稿。", 400);
        }
        String path = taskId != null ? "/v1/tasks/message" : submit ? "/v1/dictation/submit" : "/v1/dictation";
        JSONObject reply = request(path, payload, "application/json");
        if (taskId != null) {
            if (!Boolean.TRUE.equals(reply.opt("accepted")) ||
                    !validTaskReceipt(taskId, optionalText(reply, "taskId"))) {
                throw new Failure("未收到任务回执，请先在电脑核对该任务。", 0);
            }
            return reply.optBoolean("queued");
        }
        if (submit && !reply.optBoolean("submitted", false)) {
            throw new Failure("未收到提交确认，请先核对电脑上的聊天窗口。", 0);
        }
        return false;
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
            boolean waitForTask = path.startsWith("/v1/tasks") || "/v1/completion/submit".equals(path);
            connection.setReadTimeout("/v1/transcribe".equals(path) ? 70_000 : waitForTask ? 20_000 : 8_000);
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
                if (ok && (status == 200 || status == 202
                        && ("/v1/tasks/message".equals(path) || "/v1/tasks/new".equals(path)))) {
                    return reply;
                }
                Object message = reply.opt("error");
                throw new Failure(message instanceof String && !((String) message).isEmpty()
                        ? (String) message : "电脑接收失败，请重试。", status >= 400 ? status : 0, reply);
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
