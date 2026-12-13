package com.yuyin.voicebridge;

import android.content.SharedPreferences;

// Stable keys match the HarmonyOS settings. A missing key preserves the original two-way switch.
enum ListeningEffect {
    LIGHT("lightWave", "流光声浪", R.id.lightWaveEffect),
    DOTS("dotWave", "彩色点阵", R.id.dotWaveEffect),
    PULSE("pulse", "霓虹节拍", R.id.pulseEffect),
    CATS("cats", "猫咪合唱", R.id.catsEffect),
    SILK("silk", "极光丝带", R.id.silkEffect),
    ROCKET("rocket", "像素飞船", R.id.rocketEffect);

    private static final String PREFERENCE = "listeningEffect";
    final String key;
    final String label;
    final int id;

    ListeningEffect(String key, String label, int id) {
        this.key = key;
        this.label = label;
        this.id = id;
    }

    static ListeningEffect load(SharedPreferences prefs) {
        String key = prefs.getString(PREFERENCE, "");
        for (ListeningEffect effect : values()) {
            if (effect.key.equals(key)) return effect;
        }
        return key.isEmpty() && prefs.getBoolean("dotWaveEffect", false) ? DOTS : LIGHT;
    }

    void save(SharedPreferences prefs) {
        prefs.edit().putString(PREFERENCE, key).apply();
    }

    static float previewLevel(long ms) {
        double t = ms / 1000.0;
        double beat = 0.5 + 0.5 * Math.cos(t * 8.4 + 0.7 * Math.sin(t * 4.2));
        double phrase = Math.min(1, Math.max(0, 0.67 + 0.68 * Math.cos(t * 2.1 - 1.1)));
        return (float) (0.06 + phrase * (0.18 + 0.65 * beat));
    }
}
