package com.yuyin.voicebridge;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;

/** Collects 16 kHz mono PCM without buffering a second copy of the entire recording. */
final class PcmSpeechSegments {
    static final int SAMPLE_RATE = 16_000;
    static final int SECONDS_LIMIT = 10 * 60;
    private static final int BYTES_PER_SECOND = SAMPLE_RATE * 2;
    static final int REQUEST_LIMIT = 60 * BYTES_PER_SECOND;
    private static final int CAPTURE_LIMIT = SECONDS_LIMIT * BYTES_PER_SECOND;
    private static final int ENERGY_WINDOW = BYTES_PER_SECOND / 50;

    private final byte[] buffer = new byte[REQUEST_LIMIT];
    private final List<byte[]> segments = new ArrayList<>();
    private int buffered;
    private int recorded;

    int size() {
        return recorded;
    }

    int remaining() {
        return CAPTURE_LIMIT - recorded;
    }

    void append(byte[] bytes, int length) {
        int available = Math.min(length, remaining());
        available -= available % 2;
        int offset = 0;
        while (offset < available) {
            if (buffered == buffer.length) split();
            int count = Math.min(available - offset, buffer.length - buffered);
            System.arraycopy(bytes, offset, buffer, buffered, count);
            offset += count;
            buffered += count;
            recorded += count;
        }
    }

    List<byte[]> finish() {
        if (buffered > 0) {
            segments.add(Arrays.copyOf(buffer, buffered));
            buffered = 0;
        }
        return segments;
    }

    private void split() {
        int boundary = REQUEST_LIMIT;
        long quietest = Long.MAX_VALUE;
        // Choose a quieter cut in the last four seconds, leaving enough audio for the next request.
        for (int end = REQUEST_LIMIT - 4 * BYTES_PER_SECOND;
                end <= REQUEST_LIMIT - BYTES_PER_SECOND / 2; end += ENERGY_WINDOW) {
            long energy = energyBefore(end);
            if (energy <= quietest) {
                boundary = end;
                quietest = energy;
            }
        }
        segments.add(Arrays.copyOf(buffer, boundary));
        buffered -= boundary;
        System.arraycopy(buffer, boundary, buffer, 0, buffered);
    }

    private long energyBefore(int end) {
        long energy = 0;
        for (int i = end - ENERGY_WINDOW; i < end; i += 2) {
            short sample = (short) ((buffer[i] & 0xff) | (buffer[i + 1] << 8));
            energy += (long) sample * sample;
        }
        return energy;
    }
}
