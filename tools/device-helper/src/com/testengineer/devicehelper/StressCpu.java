package com.testengineer.devicehelper;

import java.io.BufferedReader;
import java.io.File;
import java.io.FileReader;
import java.io.FileWriter;
import java.io.IOException;
import java.util.concurrent.atomic.AtomicLong;

/**
 * CPU 压力。按核数起线程，每个周期里按负载比例做整数和浮点运算，其余时间休眠。
 * 结果写到 volatile 字段，避免被运行时优化掉。
 */
public final class StressCpu {
    private final int threads;
    private final int duty;
    private final File stopFile;
    private final File outFile;
    private final long deadlineMs;
    private final AtomicLong loops = new AtomicLong();
    private volatile boolean stopped;

    public static void main(String[] args) {
        try {
            new StressCpu(args).run();
        } catch (Throwable t) {
            System.err.println("stress-cpu " + t.getClass().getName() + ": " + t.getMessage());
            t.printStackTrace(System.err);
            System.exit(1);
        }
    }

    private StressCpu(String[] args) {
        int count = 0;
        int load = 100;
        String stop = null;
        String out = null;
        long deadline = 0L;
        for (int i = 0; i < args.length; i++) {
            String key = args[i];
            if ("--threads".equals(key)) {
                count = parseInt(next(args, ++i), count);
            } else if ("--duty".equals(key)) {
                load = parseInt(next(args, ++i), load);
            } else if ("--stop".equals(key)) {
                stop = next(args, ++i);
            } else if ("--out".equals(key)) {
                out = next(args, ++i);
            } else if ("--deadline-ms".equals(key)) {
                deadline = parseLong(next(args, ++i), deadline);
            }
        }
        if (count <= 0) {
            count = Runtime.getRuntime().availableProcessors();
        }
        if (count < 1) {
            count = 1;
        }
        if (count > 32) {
            count = 32;
        }
        if (load < 10) {
            load = 10;
        }
        if (load > 100) {
            load = 100;
        }
        this.threads = count;
        this.duty = load;
        this.stopFile = stop == null ? null : new File(stop);
        this.outFile = out == null ? null : new File(out);
        this.deadlineMs = deadline;
    }

    private void run() throws InterruptedException {
        log("start");
        Thread[] workers = new Thread[threads];
        for (int i = 0; i < threads; i++) {
            workers[i] = new Thread(new Worker(), "te-cpu-" + i);
            workers[i].start();
        }
        long nextLog = uptimeMs() + 10000L;
        while (!shouldStop()) {
            Thread.sleep(200L);
            long now = uptimeMs();
            if (now >= nextLog) {
                log("tick");
                nextLog = now + 10000L;
            }
        }
        stopped = true;
        for (int i = 0; i < workers.length; i++) {
            workers[i].join(2000L);
        }
        log("done");
    }

    private final class Worker implements Runnable {
        @Override
        public void run() {
            long x = System.nanoTime() | 1L;
            double y = 1.0;
            while (!stopped && !shouldStop()) {
                long begin = System.nanoTime();
                long workNs = duty >= 100 ? 50_000_000L : 100_000_000L * duty / 100L;
                long end = begin + workNs;
                long count = 0L;
                while (System.nanoTime() < end) {
                    x = x * 1103515245L + 12345L;
                    y = Math.sqrt((x & 0xffffL) + 1.0) + y * 0.0000001;
                    count++;
                }
                if (y == Double.NEGATIVE_INFINITY) {
                    System.err.println(y);
                }
                loops.addAndGet(count);
                if (duty < 100) {
                    long rest = 100_000_000L - (System.nanoTime() - begin);
                    if (rest > 2_000_000L) {
                        try {
                            Thread.sleep(rest / 1_000_000L);
                        } catch (InterruptedException ex) {
                            return;
                        }
                    }
                }
            }
        }
    }

    private boolean shouldStop() {
        if (stopped) {
            return true;
        }
        if (stopFile != null && stopFile.exists()) {
            return true;
        }
        return deadlineMs > 0L && uptimeMs() >= deadlineMs;
    }

    private void log(String event) {
        if (outFile == null) {
            return;
        }
        String line = uptimeMs() + "," + loops.get() + "," + threads + "," + duty + "," + event + "\n";
        FileWriter writer = null;
        try {
            writer = new FileWriter(outFile, true);
            writer.write(line);
        } catch (IOException ignored) {
            // 记不下行不影响运算。
        } finally {
            if (writer != null) {
                try {
                    writer.close();
                } catch (IOException ignored) {
                    // 下一行会重新打开。
                }
            }
        }
    }

    private static long uptimeMs() {
        BufferedReader reader = null;
        try {
            reader = new BufferedReader(new FileReader("/proc/uptime"));
            String text = reader.readLine();
            if (text == null) {
                return 0L;
            }
            int space = text.indexOf(' ');
            if (space > 0) {
                text = text.substring(0, space);
            }
            return (long) (Double.parseDouble(text.trim()) * 1000.0);
        } catch (IOException | NumberFormatException ex) {
            return 0L;
        } finally {
            if (reader != null) {
                try {
                    reader.close();
                } catch (IOException ignored) {
                    return 0L;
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
