// SPDX-License-Identifier: MIT
package com.rdpsync.probe;

import android.media.MediaCodec;
import android.media.MediaCodecInfo;
import android.media.MediaFormat;
import android.os.Build;
import android.os.Process;
import android.util.Base64;

import java.nio.ByteBuffer;
import java.util.Arrays;

/**
 * Short, low-priority encoder timing sample for a future connection.
 * No display capture, input, accounts, sockets, file writes or system settings.
 * The generated luma sweep is decoded by the controller's actual playback backend.
 */
public final class CodecProbe {
    private static final int FRAMES = 8;
    private static final int MAX_BYTES = 24 * 1024;

    private static String sample(String mime, String tag, int width, int height, boolean fixture) throws Exception {
        MediaCodec codec = MediaCodec.createEncoderByType(mime);
        try {
            MediaCodecInfo info = codec.getCodecInfo();
            boolean hardware = info.isHardwareAccelerated() && !info.isSoftwareOnly();
            MediaCodecInfo.CodecCapabilities caps = info.getCapabilitiesForType(mime);
            if (!fixture && (!hardware || caps.getMaxSupportedInstances() < 2)) return "";
            if (!caps.getVideoCapabilities().isSizeSupported(width, height)) return "";
            MediaFormat format = MediaFormat.createVideoFormat(mime, width, height);
            format.setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatYUV420Flexible);
            format.setInteger(MediaFormat.KEY_BIT_RATE, 3000000);
            format.setInteger(MediaFormat.KEY_FRAME_RATE, 60);
            format.setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 1);
            format.setInteger(MediaFormat.KEY_PRIORITY, 1);
            format.setInteger(MediaFormat.KEY_MAX_B_FRAMES, 0);
            codec.configure(format, null, null, MediaCodec.CONFIGURE_FLAG_ENCODE);
            codec.start();
            int luma = width * height;
            byte[] input = new byte[luma * 3 / 2];
            Arrays.fill(input, luma, input.length, (byte)128);
            MediaCodec.BufferInfo buffer = new MediaCodec.BufferInfo();
            long[] timings = new long[FRAMES - 2];
            long deadline = System.nanoTime() + 1_500_000_000L;
            int total = 0;
            byte[] config = null;
            StringBuilder encoded = new StringBuilder();
            for (int i = 0; i < FRAMES; i++) {
                Arrays.fill(input, 0, luma, (byte)48);
                Arrays.fill(input, width * i * 16, width * (i + 2) * 16, (byte)204);
                int slot = codec.dequeueInputBuffer(100000);
                if (slot < 0) return "";
                ByteBuffer target = codec.getInputBuffer(slot);
                if (target == null || target.remaining() < input.length) return "";
                target.put(input);
                long start = System.nanoTime();
                long pts = (i + 1) * 16667L;
                codec.queueInputBuffer(slot, 0, input.length, pts, 0);
                while (true) {
                    if (System.nanoTime() > deadline) return "";
                    int index = codec.dequeueOutputBuffer(buffer, 100000);
                    if (index == MediaCodec.INFO_TRY_AGAIN_LATER) return "";
                    if (index < 0) continue;
                    long elapsed = Math.max(1, (System.nanoTime() - start) / 1000);
                    if (buffer.size <= 0 || buffer.size > MAX_BYTES - total) return "";
                    total += buffer.size;
                    ByteBuffer out = codec.getOutputBuffer(index);
                    if (out == null) return "";
                    byte[] bytes = new byte[buffer.size];
                    out.position(buffer.offset);
                    out.get(bytes);
                    codec.releaseOutputBuffer(index, false);
                    if ((buffer.flags & MediaCodec.BUFFER_FLAG_CODEC_CONFIG) != 0) {
                        config = bytes;
                        continue;
                    }
                    if (config == null || buffer.presentationTimeUs != pts ||
                            (i == 0 && (buffer.flags & MediaCodec.BUFFER_FLAG_KEY_FRAME) == 0)) return "";
                    if (i >= 2) timings[i - 2] = elapsed;
                    encoded.append(' ').append(Base64.encodeToString(bytes, Base64.NO_WRAP));
                    break;
                }
            }
            Arrays.sort(timings);
            return "RDC1 " + tag + " " + (hardware ? 1 : 0) + " " + width + " " + height + " "
                + timings[timings.length / 2] + " " + timings[timings.length - 1] + " "
                + Base64.encodeToString(config, Base64.NO_WRAP) + encoded;
        } finally {
            codec.release();
        }
    }

    public static void main(String[] args) {
        if (Build.VERSION.SDK_INT < 29 || args.length < 2 || args.length > 3) return;
        Process.setThreadPriority(Process.THREAD_PRIORITY_BACKGROUND);
        int width = Integer.parseInt(args[0]);
        int height = Integer.parseInt(args[1]);
        if (width < 160 || height < 160 || width > 1920 || height > 1920 || width * height > 1920 * 1440 ||
                (width & 7) != 0 || (height & 7) != 0) return;
        // CI can exercise the pipeline on software emulators. It never overrides the hardware field.
        boolean fixture = args.length == 3 && "fixture".equals(args[2]);
        for (String tag : new String[] { "avc", "hevc" }) {
            try {
                String row = sample("video/" + tag, tag, width, height, fixture);
                if (!row.isEmpty()) System.out.println(row);
                else if (!fixture) break;
            } catch (Exception | LinkageError ignored) {
                if (!fixture) break;
            }
        }
    }
}
