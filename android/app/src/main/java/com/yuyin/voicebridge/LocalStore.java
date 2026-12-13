package com.yuyin.voicebridge;

import android.content.ContentValues;
import android.content.Context;
import android.content.SharedPreferences;
import android.database.Cursor;
import android.database.sqlite.SQLiteDatabase;
import android.database.sqlite.SQLiteOpenHelper;

import java.util.ArrayList;
import java.util.List;
import java.util.Objects;

final class LocalStore extends SQLiteOpenHelper {
    static final int PROMPT_LIMIT = 8000;
    static final int PHRASE_LIMIT = 1000;
    private static final long NEW_CHAT_GRACE_MS = 120_000;
    private final SharedPreferences legacyPreferences;

    static final class Recipient {
        static final Recipient CURRENT_INPUT = new Recipient(null, null, null, null);
        static final Recipient NEEDS_SELECTION = new Recipient(null, null, null, null, true);

        final String taskId, title, createProvider, projectId;
        final boolean needsSelection;

        Recipient(String taskId, String title, String createProvider, String projectId) {
            this(taskId, title, createProvider, projectId, false);
        }

        private Recipient(String taskId, String title, String createProvider, String projectId,
                boolean needsSelection) {
            this.taskId = taskId;
            this.title = title;
            this.createProvider = createProvider;
            this.projectId = projectId;
            this.needsSelection = needsSelection;
        }

        boolean creating() {
            return createProvider != null;
        }

        boolean isTask() {
            return taskId != null || creating();
        }

        ReceiverClient.TaskProvider taskProvider() {
            return creating() ? ReceiverClient.TaskProvider.fromKey(createProvider)
                    : ReceiverClient.TaskProvider.forTaskId(taskId);
        }

        boolean sameTarget(Recipient other) {
            return Objects.equals(taskId, other.taskId)
                    && Objects.equals(createProvider, other.createProvider)
                    && Objects.equals(projectId, other.projectId)
                    && needsSelection == other.needsSelection;
        }
    }

    static final class Draft {
        final String text, id, address, code;
        final boolean submit, manualSendRequired;
        final Recipient recipient;
        final DesktopCompletion.Origin completion;

        Draft(Cursor row) {
            text = row.getString(0);
            id = row.getString(1);
            address = row.getString(2);
            code = row.getString(3);
            submit = row.getInt(4) != 0;
            recipient = new Recipient(row.getString(5), row.getString(6), row.getString(7), row.getString(8));
            completion = row.isNull(9) && row.isNull(10) && row.isNull(11) ? null
                    : new DesktopCompletion.Origin(row.getString(9), row.getString(10), row.getString(11));
            manualSendRequired = row.getInt(12) != 0;
        }

        boolean pending() {
            return id != null;
        }
    }

    static final class Phrase {
        final String id, text;

        Phrase(Cursor row) {
            id = row.getString(0);
            text = row.getString(1);
        }
    }

    LocalStore(Context ctx) {
        super(ctx.getApplicationContext(), "voice-library.db", null, 7);
        legacyPreferences = ctx.getSharedPreferences(MicBubble.PREF, Context.MODE_PRIVATE);
    }

    @Override
    public void onCreate(SQLiteDatabase db) {
        db.execSQL(
                "CREATE TABLE draft (n INTEGER PRIMARY KEY, text TEXT NOT NULL, id TEXT, address"
                    + " TEXT, code TEXT, submit INTEGER NOT NULL DEFAULT 0, task_id TEXT, task_title TEXT,"
                    + " create_provider TEXT, project_id TEXT, completion_address TEXT,"
                    + " completion_code TEXT, completion_token TEXT, manual_send INTEGER NOT NULL DEFAULT 0)");
        db.execSQL("INSERT INTO draft(n,text) VALUES(1,'')");
        db.execSQL(
                "CREATE TABLE phrases (id TEXT PRIMARY KEY, text TEXT NOT NULL, date INTEGER NOT"
                    + " NULL)");
        createRecipientTable(db);
    }

    @Override
    public void onUpgrade(SQLiteDatabase db, int oldVersion, int newVersion) {
        if (oldVersion < 2) {
            db.execSQL("ALTER TABLE draft ADD COLUMN task_id TEXT");
            db.execSQL("ALTER TABLE draft ADD COLUMN task_title TEXT");
        }
        if (oldVersion < 3) {
            db.execSQL("ALTER TABLE draft ADD COLUMN create_provider TEXT");
            db.execSQL("ALTER TABLE draft ADD COLUMN project_id TEXT");
            createRecipientTable(db);
        } else if (oldVersion < 4) {
            db.execSQL("ALTER TABLE recipient ADD COLUMN needs_selection INTEGER NOT NULL DEFAULT 0");
        }
        if (oldVersion < 5) {
            db.execSQL("ALTER TABLE draft ADD COLUMN completion_address TEXT");
            db.execSQL("ALTER TABLE draft ADD COLUMN completion_code TEXT");
            db.execSQL("ALTER TABLE draft ADD COLUMN completion_token TEXT");
        }
        if (oldVersion < 6) {
            db.execSQL("ALTER TABLE draft ADD COLUMN manual_send INTEGER NOT NULL DEFAULT 0");
            db.execSQL("UPDATE draft SET manual_send=1 WHERE n=1 AND id IS NULL AND length(trim(text))>0");
        }
        if (oldVersion >= 3 && oldVersion < 7) {
            db.execSQL("ALTER TABLE recipient ADD COLUMN new_chat_until INTEGER NOT NULL DEFAULT 0");
        }
    }

    private void createRecipientTable(SQLiteDatabase db) {
        db.execSQL("CREATE TABLE recipient (n INTEGER PRIMARY KEY, task_id TEXT, task_title TEXT,"
                + " create_provider TEXT, project_id TEXT, needs_selection INTEGER NOT NULL DEFAULT 0,"
                + " new_chat_until INTEGER NOT NULL DEFAULT 0)");
        db.execSQL("INSERT INTO recipient(n,task_id,task_title) VALUES(1,?,?)", new Object[] {
                legacyPreferences.getString("selectedTaskId", null),
                legacyPreferences.getString("selectedTaskTitle", null)
        });
    }

    Recipient recipient() {
        try (Cursor c = getReadableDatabase().rawQuery(
                "SELECT task_id,task_title,create_provider,project_id,needs_selection FROM recipient WHERE n=1", null)) {
            if (!c.moveToFirst()) throw new IllegalStateException("无法读取发送对象");
            if (c.getInt(4) != 0) return Recipient.NEEDS_SELECTION;
            Recipient saved = new Recipient(c.getString(0), c.getString(1), c.getString(2), c.getString(3));
            return saved.isTask() && saved.taskProvider() == null ? Recipient.NEEDS_SELECTION : saved;
        }
    }

    void selectRecipient(Recipient recipient) {
        SQLiteDatabase db = getWritableDatabase();
        db.beginTransaction();
        try {
            ContentValues values = selectionValues(recipient);
            if (!Objects.equals(recipient.taskId, recipient().taskId)) values.put("new_chat_until", 0);
            db.update("recipient", values, "n=1", null);
            db.setTransactionSuccessful();
        } finally {
            db.endTransaction();
        }
    }

    boolean markRecipientUnavailable(String taskId) {
        SQLiteDatabase db = getWritableDatabase();
        db.beginTransaction();
        try {
            long now = System.currentTimeMillis();
            ContentValues selection = selectionValues(Recipient.NEEDS_SELECTION);
            selection.put("new_chat_until", 0);
            boolean changed = db.update("recipient", selection,
                    "n=1 AND task_id=? AND (new_chat_until<=? OR new_chat_until>?)",
                    new String[] {taskId, String.valueOf(now), String.valueOf(now + NEW_CHAT_GRACE_MS)}) != 0;
            if (changed) {
                ContentValues draft = new ContentValues();
                draft.put("manual_send", 1);
                db.update("draft", draft, "n=1 AND id IS NULL AND length(trim(text))>0", null);
            }
            db.setTransactionSuccessful();
            return changed;
        } finally {
            db.endTransaction();
        }
    }

    private static ContentValues selectionValues(Recipient recipient) {
        ContentValues values = recipientValues(recipient);
        values.put("needs_selection", recipient.needsSelection ? 1 : 0);
        return values;
    }

    private static ContentValues recipientValues(Recipient recipient) {
        ContentValues values = new ContentValues();
        values.put("task_id", recipient.taskId);
        values.put("task_title", recipient.title);
        values.put("create_provider", recipient.createProvider);
        values.put("project_id", recipient.projectId);
        return values;
    }

    Draft draft() {
        try (Cursor c =
                getReadableDatabase()
                        .rawQuery(
                                "SELECT text,id,address,code,submit,task_id,task_title,create_provider,project_id,"
                                    + "completion_address,completion_code,completion_token,manual_send"
                                    + " FROM draft WHERE n=1", null)) {
            if (!c.moveToFirst()) throw new IllegalStateException("无法读取草稿");
            return new Draft(c);
        }
    }

    boolean saveDraft(String text, DesktopCompletion.Origin expectedCompletion, boolean manualSendRequired) {
        SQLiteDatabase db = getWritableDatabase();
        db.beginTransaction();
        try {
            Draft previous = draft();
            if (previous.pending() || !Objects.equals(previous.completion, expectedCompletion)) return false;
            ContentValues values = new ContentValues();
            values.put("text", text);
            boolean retained = !text.trim().isEmpty() && (manualSendRequired || previous.manualSendRequired);
            values.put("manual_send", retained ? 1 : 0);
            if (text.isEmpty()) clearCompletion(values);
            db.update("draft", values, "n=1", null);
            db.setTransactionSuccessful();
            return true;
        } finally {
            db.endTransaction();
        }
    }

    boolean acceptCompletion(String text, DesktopCompletion.Origin origin) {
        SQLiteDatabase db = getWritableDatabase();
        db.beginTransaction();
        try {
            Draft previous = draft();
            if (previous.pending() || !previous.text.isEmpty() || previous.completion != null
                    || !Recipient.CURRENT_INPUT.sameTarget(recipient())) return false;
            ContentValues values = new ContentValues();
            values.put("text", text);
            values.put("completion_address", origin.address);
            values.put("completion_code", origin.code);
            values.put("completion_token", origin.token);
            db.update("draft", values, "n=1", null);
            db.setTransactionSuccessful();
            return true;
        } finally {
            db.endTransaction();
        }
    }

    private static void clearCompletion(ContentValues values) {
        values.putNull("completion_address");
        values.putNull("completion_code");
        values.putNull("completion_token");
    }

    static final class DraftChanged extends IllegalStateException {}

    Draft prepare(String text, String address, String code, boolean submit, Recipient recipient, String expectedId,
            DesktopCompletion.Origin expectedCompletion) {
        SQLiteDatabase db = getWritableDatabase();
        db.beginTransaction();
        try {
            Draft previous = draft();
            // Another Activity instance can receive the ACK during a rotation or background return.
            // A stale button must neither allocate a new request ID nor dispatch another Activity's attempt.
            if (!Objects.equals(expectedId, previous.id)) throw new DraftChanged();
            if (!Objects.equals(expectedCompletion, previous.completion)) throw new DraftChanged();
            if (previous.completion != null && (!submit || !Recipient.CURRENT_INPUT.sameTarget(recipient)
                    || !previous.completion.belongsTo(address, code)
                    || !DesktopCompletion.validToken(previous.completion.token))) {
                throw new IllegalStateException("补全草稿需要发送到原电脑上的 Codex 聊天。");
            }
            if (previous.pending()) {
                if (!address.equals(previous.address)
                        || !code.equals(previous.code)
                        || submit != previous.submit
                        || !recipient.sameTarget(previous.recipient)
                        || !text.equals(previous.text)) {
                    throw new IllegalStateException("请核对原电脑，再重试或解除草稿锁定。");
                }
            } else {
                if (!text.equals(previous.text.trim()) || !recipient.sameTarget(recipient()) || recipient.needsSelection)
                    throw new DraftChanged();
                ContentValues values = recipientValues(recipient);
                values.put("id", java.util.UUID.randomUUID().toString());
                values.put("text", text);
                values.put("address", address);
                values.put("code", code);
                values.put("submit", submit ? 1 : 0);
                db.update("draft", values, "n=1", null);
            }
            Draft result = draft();
            db.setTransactionSuccessful();
            return result;
        } finally {
            db.endTransaction();
        }
    }

    // A delayed acknowledgement may arrive after another activity has opened a new draft.
    void acknowledge(Draft sent, Recipient created) {
        SQLiteDatabase db = getWritableDatabase();
        db.beginTransaction();
        try {
            ContentValues values = unlockedValues();
            values.put("text", "");
            values.put("manual_send", 0);
            clearCompletion(values);
            int cleared = db.update("draft", values, "n=1 AND id=?", new String[] {sent.id});
            if (cleared != 0 && created != null) {
                ContentValues selection = selectionValues(created);
                selection.put("new_chat_until", System.currentTimeMillis() + NEW_CHAT_GRACE_MS);
                db.update("recipient", selection,
                        "n=1 AND create_provider=? AND IFNULL(project_id,'')=?",
                        new String[] {sent.recipient.createProvider, Objects.toString(sent.recipient.projectId, "")});
            }
            db.setTransactionSuccessful();
        } finally {
            db.endTransaction();
        }
    }

    void unlock(String id) {
        ContentValues values = unlockedValues();
        values.put("manual_send", 1);
        getWritableDatabase().update("draft", values, "n=1 AND id=?", new String[] {id});
    }

    boolean rejectUnavailable(Draft attempt, boolean unlock) {
        if (!unlock) return false;
        SQLiteDatabase db = getWritableDatabase();
        db.beginTransaction();
        try {
            boolean changed = false;
            if (attempt.id.equals(draft().id)) {
                changed = markRecipientUnavailable(attempt.recipient.taskId);
                unlock(attempt.id);
            }
            db.setTransactionSuccessful();
            return changed;
        } finally {
            db.endTransaction();
        }
    }

    private static ContentValues unlockedValues() {
        ContentValues values = recipientValues(Recipient.CURRENT_INPUT);
        values.putNull("id");
        values.putNull("address");
        values.putNull("code");
        values.put("submit", 0);
        return values;
    }

    List<Phrase> phrases() {
        List<Phrase> rows = new ArrayList<>();
        try (Cursor c =
                getReadableDatabase().rawQuery("SELECT id,text FROM phrases ORDER BY date DESC,rowid DESC", null)) {
            while (c.moveToNext()) rows.add(new Phrase(c));
        }
        return rows;
    }

    void savePhrase(String id, String text) {
        String value = text.trim();
        if (value.isEmpty() || value.length() > PHRASE_LIMIT)
            throw new IllegalArgumentException("常用语须为 1 到 1000 个字符。");
        SQLiteDatabase db = getWritableDatabase();
        ContentValues row = new ContentValues();
        row.put("text", value);
        if (id != null) {
            db.update("phrases", row, "id=?", new String[] {id});
            return;
        }
        if (android.database.DatabaseUtils.queryNumEntries(db, "phrases") >= 100)
            throw new IllegalStateException("最多保存 100 条常用语。");
        row.put("id", java.util.UUID.randomUUID().toString());
        row.put("date", System.currentTimeMillis());
        db.insertOrThrow("phrases", null, row);
    }

    void removePhrase(String id) {
        getWritableDatabase().delete("phrases", "id=?", new String[] {id});
    }
}
