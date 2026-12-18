// SPDX-FileCopyrightText: 2026 StudyOS contributors
// SPDX-License-Identifier: AGPL-3.0-only

package io.studyos.app.reminders.sync;

import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.nio.charset.StandardCharsets;
import java.nio.file.AtomicMoveNotSupportedException;
import java.nio.file.Files;
import java.nio.file.StandardCopyOption;
import java.util.Map;

/**
 * Atomic, account-singleton JSON state file with a last-good backup.
 *
 * <p>Write protocol: serialise -> write + fsync {@code state.json.tmp} -> atomic replace
 * {@code state.json} -> write + fsync the backup copy as {@code state.json.bak}. A crash before
 * the replace leaves the previous main file untouched; a crash during/after the replace leaves
 * either the new main file or, if it is truncated by the storage layer, the previous backup.
 * {@link #load()} validates the main file, falls back to the backup, and re-materialises a
 * corrupt main from it. Nothing is loaded unless it parses as a complete state document.
 */
public final class ReminderStore {

    public static final String STATE_FILE = "state.json";
    public static final String BACKUP_FILE = "state.json.bak";
    public static final String TEMP_FILE = "state.json.tmp";
    private static final int MAX_FILE_BYTES = 4 * 1024 * 1024;

    private final File directory;

    public ReminderStore(File directory) {
        if (directory == null) throw new IllegalArgumentException("directory");
        this.directory = directory;
    }

    public File directory() {
        return directory;
    }

    public File stateFile() {
        return new File(directory, STATE_FILE);
    }

    public static final class LoadResult {
        public final ReminderSyncState state;
        public final boolean recoveredFromBackup;
        public final boolean corruptFileFound;

        LoadResult(ReminderSyncState state, boolean recoveredFromBackup, boolean corruptFileFound) {
            this.state = state;
            this.recoveredFromBackup = recoveredFromBackup;
            this.corruptFileFound = corruptFileFound;
        }
    }

    public LoadResult load() throws IOException {
        File main = stateFile();
        File bak = new File(directory, BACKUP_FILE);
        boolean corrupt = false;
        if (main.isFile()) {
            ReminderSyncState parsed = tryRead(main);
            if (parsed != null) {
                new File(directory, TEMP_FILE).delete();
                return new LoadResult(parsed, false, false);
            }
            corrupt = true;
        } else if (main.exists()) {
            corrupt = true;
        }

        if (bak.isFile()) {
            ReminderSyncState backup = tryRead(bak);
            if (backup != null) {
                // Keep the damaged file for diagnosis, then re-materialise the main file from
                // the last known-good backup.
                byte[] bytes = readBytes(bak);
                if (corrupt) quarantine(main);
                writeAtomic(main, bytes);
                return new LoadResult(backup, true, corrupt);
            }
        }
        if (corrupt) quarantine(main);
        return new LoadResult(null, false, corrupt);
    }

    public void save(ReminderSyncState state) throws IOException {
        if (state == null) throw new IllegalArgumentException("state");
        byte[] bytes = MiniJson.stringify(state.toJsonObject()).getBytes(StandardCharsets.UTF_8);
        if (!directory.isDirectory() && !directory.mkdirs() && !directory.isDirectory()) {
            throw new IOException("store_dir_unavailable");
        }
        File main = stateFile();
        File tmp = new File(directory, TEMP_FILE);
        writeSynced(tmp, bytes);
        replace(tmp, main);
        File bakTmp = new File(directory, BACKUP_FILE + ".tmp");
        writeSynced(bakTmp, bytes);
        replace(bakTmp, new File(directory, BACKUP_FILE));
    }

    public void clear() {
        new File(directory, STATE_FILE).delete();
        new File(directory, BACKUP_FILE).delete();
        new File(directory, TEMP_FILE).delete();
        new File(directory, BACKUP_FILE + ".tmp").delete();
    }

    private ReminderSyncState tryRead(File file) {
        try {
            byte[] bytes = readBytes(file);
            String text = new String(bytes, StandardCharsets.UTF_8);
            Map<String, Object> root = MiniJson.parseObject(text);
            return ReminderSyncState.fromJsonObject(root);
        } catch (IOException | MiniJson.JsonException | RuntimeException e) {
            return null;
        }
    }

    private static byte[] readBytes(File file) throws IOException {
        if (file.length() > MAX_FILE_BYTES) throw new IOException("store_too_large");
        ByteArrayOutputStream out = new ByteArrayOutputStream((int) Math.max(64, Math.min(file.length(), 65536)));
        try (InputStream in = new FileInputStream(file)) {
            byte[] buf = new byte[8192];
            int n;
            while ((n = in.read(buf)) > 0) out.write(buf, 0, n);
        }
        return out.toByteArray();
    }

    private static void writeSynced(File file, byte[] bytes) throws IOException {
        try (FileOutputStream out = new FileOutputStream(file, false)) {
            out.write(bytes);
            out.flush();
            out.getFD().sync();
        }
    }

    private static void writeAtomic(File target, byte[] bytes) throws IOException {
        File tmp = new File(target.getParentFile(), target.getName() + ".restore");
        writeSynced(tmp, bytes);
        replace(tmp, target);
    }

    /**
     * java.nio.file.Files exists from Android API 26; minSdk is 24. The NIO path (atomic move,
     * also correct on Windows where File.renameTo cannot replace an existing file) is tried
     * first and a best-effort delete+rename fallback is used only when NIO is unavailable.
     */
    private static void replace(File source, File target) throws IOException {
        try {
            Files.move(source.toPath(), target.toPath(),
                    StandardCopyOption.ATOMIC_MOVE, StandardCopyOption.REPLACE_EXISTING);
            return;
        } catch (AtomicMoveNotSupportedException | UnsupportedOperationException e) {
            // fall through
        } catch (NoClassDefFoundError e) {
            // Android API 24/25: java.nio.file is absent - fall through.
        } catch (IOException e) {
            if (!source.exists()) throw e;
            // Windows can refuse an atomic replace while another process reads the file; the
            // fallback below still ends with either the old or the new complete document.
        }
        if (target.exists() && !target.delete()) throw new IOException("store_replace_failed");
        if (!source.renameTo(target)) throw new IOException("store_replace_failed");
    }

    private void quarantine(File main) {
        File bad = new File(directory, "state.json.corrupt");
        if (bad.exists()) bad.delete();
        if (main.exists()) main.renameTo(bad);
    }
}
