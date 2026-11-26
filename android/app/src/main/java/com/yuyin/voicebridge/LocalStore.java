package com.yuyin.voicebridge;

import android.content.ContentValues;
import android.content.Context;
import android.database.Cursor;
import android.database.sqlite.SQLiteDatabase;
import android.database.sqlite.SQLiteOpenHelper;

import java.util.ArrayList;
import java.util.List;

final class LocalStore extends SQLiteOpenHelper {
    static final int PROMPT_LIMIT = 8000;
    static final int PHRASE_LIMIT = 1000;

    static final class Draft {
        final String text, id, address, code;
        final boolean submit;

        Draft(Cursor row) {
            text = row.getString(0);
            id = row.getString(1);
            address = row.getString(2);
            code = row.getString(3);
            submit = row.getInt(4) != 0;
        }

        boolean pending() {
            return id != null;
        }
    }

    static final class Item {
        final String id, text;
        final long date;
        final boolean submitted;

        Item(Cursor row) {
            id = row.getString(0);
            text = row.getString(1);
            date = row.getLong(2);
            submitted = row.getInt(3) != 0;
        }
    }

    LocalStore(Context ctx) {
        super(ctx.getApplicationContext(), "voice-library.db", null, 1);
    }

    @Override
    public void onCreate(SQLiteDatabase db) {
        db.execSQL(
                "CREATE TABLE draft (n INTEGER PRIMARY KEY, text TEXT NOT NULL, id TEXT, address"
                    + " TEXT, code TEXT, submit INTEGER NOT NULL DEFAULT 0)");
        db.execSQL("INSERT INTO draft(n,text) VALUES(1,'')");
        db.execSQL(
                "CREATE TABLE history (id TEXT PRIMARY KEY, text TEXT NOT NULL, date INTEGER NOT"
                    + " NULL, submitted INTEGER NOT NULL)");
        db.execSQL(
                "CREATE TABLE phrases (id TEXT PRIMARY KEY, text TEXT NOT NULL, date INTEGER NOT"
                    + " NULL)");
    }

    @Override
    public void onUpgrade(SQLiteDatabase db, int oldVersion, int newVersion) {
        throw new IllegalStateException("本地记录版本不兼容");
    }

    Draft draft() {
        try (Cursor c =
                getReadableDatabase()
                        .rawQuery(
                                "SELECT text,id,address,code,submit FROM draft WHERE n=1", null)) {
            if (!c.moveToFirst()) throw new IllegalStateException("无法读取草稿");
            return new Draft(c);
        }
    }

    void saveDraft(String text) {
        ContentValues values = new ContentValues();
        values.put("text", text);
        getWritableDatabase().update("draft", values, "n=1 AND id IS NULL", null);
    }

    static final class DraftChanged extends IllegalStateException {}

    Draft prepare(String text, String address, String code, boolean submit, String expectedId) {
        SQLiteDatabase db = getWritableDatabase();
        db.beginTransaction();
        try {
            Draft previous = draft();
            // Another Activity instance can receive the ACK during a rotation or background return.
            // A tap on its stale retry button must never allocate a different request id.
            if (expectedId != null && !expectedId.equals(previous.id)) throw new DraftChanged();
            if (previous.pending()) {
                if (!address.equals(previous.address)
                        || !code.equals(previous.code)
                        || submit != previous.submit
                        || !text.equals(previous.text)) {
                    throw new IllegalStateException("请核对原电脑，再重试或解除草稿锁定。");
                }
            } else {
                ContentValues values = new ContentValues();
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

    // Called only after the receiver explicitly acknowledges this id. Archiving and clearing are
    // one commit.
    void acknowledge(Draft sent) {
        SQLiteDatabase db = getWritableDatabase();
        db.beginTransaction();
        try {
            db.execSQL(
                    "INSERT OR IGNORE INTO history(id,text,date,submitted) VALUES(?,?,?,?)",
                    new Object[] {
                        sent.id, sent.text, System.currentTimeMillis(), sent.submit ? 1 : 0
                    });
            db.execSQL(
                    "DELETE FROM history WHERE rowid NOT IN (SELECT rowid FROM history ORDER BY"
                        + " date DESC,rowid DESC LIMIT 200)");
            db.execSQL(
                    "UPDATE draft SET text='',id=NULL,address=NULL,code=NULL,submit=0 WHERE n=1 AND"
                        + " id=?",
                    new Object[] {sent.id});
            db.setTransactionSuccessful();
        } finally {
            db.endTransaction();
        }
    }

    void unlock(String id) {
        getWritableDatabase()
                .execSQL(
                        "UPDATE draft SET id=NULL,address=NULL,code=NULL,submit=0 WHERE n=1 AND"
                            + " id=?",
                        new Object[] {id});
    }

    List<Item> items(boolean history) {
        String sql =
                history
                        ? "SELECT id,text,date,submitted FROM history"
                        : "SELECT id,text,date,0 FROM phrases";
        List<Item> rows = new ArrayList<>();
        try (Cursor c =
                getReadableDatabase().rawQuery(sql + " ORDER BY date DESC,rowid DESC", null)) {
            while (c.moveToNext()) rows.add(new Item(c));
        }
        return rows;
    }

    void phrase(String id, String text) {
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

    void remove(boolean history, String id) {
        getWritableDatabase().delete(history ? "history" : "phrases", "id=?", new String[] {id});
    }
}
