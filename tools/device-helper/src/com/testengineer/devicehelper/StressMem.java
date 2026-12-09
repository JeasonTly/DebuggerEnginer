package com.testengineer.devicehelper;

import android.os.SharedMemory;

import java.io.BufferedReader;
import java.io.File;
import java.io.FileReader;
import java.io.FileWriter;
import java.io.IOException;
import java.nio.ByteBuffer;
import java.util.ArrayList;
import java.util.List;

/**
 * 内存加压。用 SharedMemory 按块占用，每 4KB 写一次，让页真正进入物理内存。
 * 直接 ByteBuffer 在这台手机上大约 192 MB 就会申请失败，所以不用它。
 * 启动后把自己的 oom_score_adj 调高，避免低内存时先杀系统进程。
 * 可用内存低于下限就释放一块。进程退出时释放全部。
 */
public final class StressMem {
    private static final int PAGE = 4096;

    private final int floorMb;
    private final int targetPercent;
    private final int chunkMb;
    private final int oomAdj;
    private final int maxMb;
    private final File stopFile;
    private final File outFile;
    private final long deadlineMs;
    private final List<Block> blocks = new ArrayList<Block>();
    private long allocatedBytes;

    private static final class Block {
        final SharedMemory memory;
        final ByteBuffer buffer;

        Block(SharedMemory memory, ByteBuffer buffer) {
            this.memory = memory;
            this.buffer = buffer;
        }
    }

    public static void main(String[] args) {
        try {
            new StressMem(args).run();
        } catch (Throwable t) {
            System.err.println("stress-mem " + t.getClass().getName() + ": " + t.getMessage());
            t.printStackTrace(System.err);
            System.exit(1);
        }
    }

    private StressMem(String[] args) {
        int floor = 768;
        int percent = 50;
        int chunk = 64;
        int adj = 850;
        int max = 0;
        String stop = null;
        String out = null;
        long deadline = 0L;
        for (int i = 0; i < args.length; i++) {
            String key = args[i];
            if ("--floor-mb".equals(key)) {
                floor = parseInt(next(args, ++i), floor);
            } else if ("--target-percent".equals(key)) {
                percent = parseInt(next(args, ++i), percent);
            } else if ("--chunk-mb".equals(key)) {
                chunk = parseInt(next(args, ++i), chunk);
            } else if ("--oom-adj".equals(key)) {
                adj = parseInt(next(args, ++i), adj);
            } else if ("--max-mb".equals(key)) {
                max = parseInt(next(args, ++i), max);
            } else if ("--stop".equals(key)) {
                stop = next(args, ++i);
            } else if ("--out".equals(key)) {
                out = next(args, ++i);
            } else if ("--deadline-ms".equals(key)) {
                deadline = parseLong(next(args, ++i), deadline);
            }
        }
        if (percent < 10) {
            percent = 10;
        }
        if (percent > 80) {
            percent = 80;
        }
        if (chunk < 1) {
            chunk = 64;
        }
        this.floorMb = floor;
        this.targetPercent = percent;
        this.chunkMb = chunk;
        this.oomAdj = adj;
        this.maxMb = max;
        this.stopFile = stop == null ? null : new File(stop);
        this.outFile = out == null ? null : new File(out);
        this.deadlineMs = deadline;
    }

    private void run() throws Exception {
        if (!raiseOomAdj()) {
            log("oom_adj_failed");
            System.err.println("oom_score_adj 没有改成 " + oomAdj);
            System.exit(2);
        }
        long availKb = memAvailableKb();
        long targetKb = targetBytes(availKb) / 1024L;
        log("start");
        while (allocatedBytes / 1024L < targetKb && !shouldStop()) {
            long remain = targetKb * 1024L - allocatedBytes;
            int size = chunkMb * 1024 * 1024;
            if (remain < size) {
                size = (int) (remain / PAGE * PAGE);
            }
            if (size < PAGE) {
                break;
            }
            long before = memAvailableKb();
            if (before >= 0 && before - (size / 1024L) < floorMb * 1024L) {
                log("floor");
                break;
            }
            SharedMemory memory = null;
            try {
                memory = SharedMemory.create("te" + blocks.size(), size);
                ByteBuffer block = memory.mapReadWrite();
                touch(block);
                blocks.add(new Block(memory, block));
                memory = null;
            } catch (Throwable error) {
                System.err.println("alloc " + error.getClass().getName() + ": " + error.getMessage());
                log("alloc_failed");
                if (memory != null) {
                    memory.close();
                }
                break;
            }
            allocatedBytes += size;
            log("alloc");
            if (memAvailableKb() >= 0 && memAvailableKb() < floorMb * 1024L) {
                releaseOne();
                log("floor");
                break;
            }
        }
        log("hold");
        long nextTouch = uptimeMs() + 30000L;
        while (!shouldStop()) {
            long now = uptimeMs();
            if (now >= nextTouch) {
                for (int i = 0; i < blocks.size(); i++) {
                    touch(blocks.get(i).buffer);
                }
                nextTouch = now + 30000L;
                log("touch");
            }
            long avail = memAvailableKb();
            if (avail >= 0 && avail < floorMb * 1024L && !blocks.isEmpty()) {
                releaseOne();
                log("release");
            }
            Thread.sleep(1000L);
        }
        releaseAll();
        log("done");
    }

    private long targetBytes(long availKb) {
        if (availKb < 0) {
            return 0L;
        }
        long leaveKb = availKb * (100 - targetPercent) / 100L;
        long floorKb = floorMb * 1024L;
        if (leaveKb < floorKb) {
            leaveKb = floorKb;
        }
        long allocKb = availKb - leaveKb;
        if (allocKb < 0) {
            allocKb = 0L;
        }
        if (maxMb > 0 && allocKb > maxMb * 1024L) {
            allocKb = maxMb * 1024L;
        }
        return allocKb * 1024L;
    }

    private boolean raiseOomAdj() {
        FileWriter writer = null;
        try {
            writer = new FileWriter("/proc/self/oom_score_adj");
            writer.write(Integer.toString(oomAdj));
            writer.write('\n');
        } catch (IOException ex) {
            return false;
        } finally {
            if (writer != null) {
                try {
                    writer.close();
                } catch (IOException ignored) {
                    return false;
                }
            }
        }
        String read = readText("/proc/self/oom_score_adj").trim();
        return Integer.toString(oomAdj).equals(read);
    }

    private boolean shouldStop() {
        if (stopFile != null && stopFile.exists()) {
            return true;
        }
        return deadlineMs > 0L && uptimeMs() >= deadlineMs;
    }

    private void releaseOne() {
        if (blocks.isEmpty()) {
            return;
        }
        Block block = blocks.remove(blocks.size() - 1);
        allocatedBytes -= block.buffer.capacity();
        if (allocatedBytes < 0) {
            allocatedBytes = 0L;
        }
        try {
            SharedMemory.unmap(block.buffer);
        } catch (Throwable ignored) {
            // 关闭区域时内核仍会收回。
        }
        try {
            block.memory.close();
        } catch (Throwable ignored) {
            // 同上。
        }
    }

    private void releaseAll() {
        while (!blocks.isEmpty()) {
            releaseOne();
        }
        System.gc();
    }

    private static void touch(ByteBuffer buffer) {
        for (int i = 0; i < buffer.capacity(); i += PAGE) {
            buffer.put(i, (byte) 1);
        }
    }

    private void log(String event) {
        if (outFile == null) {
            return;
        }
        long avail = memAvailableKb();
        String line = uptimeMs() + "," + (allocatedBytes / (1024L * 1024L)) + ","
                + (avail < 0 ? "" : Long.toString(avail / 1024L)) + "," + event + "\n";
        FileWriter writer = null;
        try {
            writer = new FileWriter(outFile, true);
            writer.write(line);
        } catch (IOException ignored) {
            // 记不下行不影响占用本身。
        } finally {
            if (writer != null) {
                try {
                    writer.close();
                } catch (IOException ignored) {
                    // 关闭失败时下一行会重新打开。
                }
            }
        }
    }

    private static long memAvailableKb() {
        BufferedReader reader = null;
        try {
            reader = new BufferedReader(new FileReader("/proc/meminfo"));
            String line;
            while ((line = reader.readLine()) != null) {
                if (line.startsWith("MemAvailable:")) {
                    String[] parts = line.split("\\s+");
                    if (parts.length >= 2) {
                        return Long.parseLong(parts[1]);
                    }
                }
            }
        } catch (IOException ex) {
            return -1L;
        } finally {
            if (reader != null) {
                try {
                    reader.close();
                } catch (IOException ignored) {
                    return -1L;
                }
            }
        }
        return -1L;
    }

    private static long uptimeMs() {
        String text = readText("/proc/uptime");
        int space = text.indexOf(' ');
        if (space > 0) {
            text = text.substring(0, space);
        }
        try {
            return (long) (Double.parseDouble(text.trim()) * 1000.0);
        } catch (NumberFormatException ex) {
            return 0L;
        }
    }

    private static String readText(String path) {
        BufferedReader reader = null;
        try {
            reader = new BufferedReader(new FileReader(path));
            String line = reader.readLine();
            return line == null ? "" : line;
        } catch (IOException ex) {
            return "";
        } finally {
            if (reader != null) {
                try {
                    reader.close();
                } catch (IOException ignored) {
                    return "";
                }
            }
        }
    }

    private static String next(String[] args, int index) {
        return index < args.length ? args[index] : "";
    }

    private static int parseInt(String text, int fallback) {
        try {
            return Integer.parseInt(text.trim());
        } catch (NumberFormatException ex) {
            return fallback;
        }
    }

    private static long parseLong(String text, long fallback) {
        try {
            return Long.parseLong(text.trim());
        } catch (NumberFormatException ex) {
            return fallback;
        }
    }
}
