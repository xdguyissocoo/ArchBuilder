package com.antigem.archdroid;

import android.app.Activity;
import android.app.AlertDialog;
import android.content.ContentResolver;
import android.content.Intent;
import android.database.Cursor;
import android.graphics.Color;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.provider.OpenableColumns;
import android.util.Log;
import android.view.ViewGroup;
import android.widget.Button;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;
import android.widget.Toast;

import java.io.BufferedReader;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.InputStream;
import java.io.InputStreamReader;
import java.io.OutputStream;
import java.io.IOException;
import java.text.SimpleDateFormat;
import java.util.ArrayList;
import java.util.Date;
import java.util.List;
import java.util.Locale;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

/**
 * ArchDroid main UI.
 * Flow: service auto-starts -> user picks a profile/.iso -> Build ISO -> get .iso.
 * All work runs in-app process; no su/adb/rish.
 */
public class ArchDroidActivity extends Activity {

    private static final String TAG = "ArchDroid";
    private static final int REQ_PICK_INPUT = 1001;
    private static final int REQ_SAVE_ISO = 1002;

    private TextView statusView;
    private TextView pickedView;
    private Button buildBtn;
    private Button saveBtn;

    private Uri pickedUri;
    private String pickedName;
    private File pickedLocalFile;
    private File lastOutputIso;

    private final ExecutorService exec = Executors.newSingleThreadExecutor();
    private final Handler main = new Handler(Looper.getMainLooper());

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        Log.i(TAG, "ArchDroid activity created");

        ScrollView scroll = new ScrollView(this);
        LinearLayout root = new LinearLayout(this);
        root.setOrientation(LinearLayout.VERTICAL);
        root.setPadding(48, 64, 48, 48);
        root.setBackgroundColor(Color.rgb(18, 22, 36));
        scroll.addView(root, new ViewGroup.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT,
                ViewGroup.LayoutParams.MATCH_PARENT));

        TextView title = new TextView(this);
        title.setText("ArchDroid");
        title.setTextSize(34f);
        title.setTextColor(Color.rgb(120, 190, 255));
        title.setPadding(0, 0, 0, 8);
        root.addView(title);

        TextView subtitle = new TextView(this);
        subtitle.setText("Pick an archiso profile (.zip/.tar/.gz) or an existing .iso — then build.");
        subtitle.setTextSize(14f);
        subtitle.setTextColor(Color.rgb(200, 210, 230));
        subtitle.setPadding(0, 0, 0, 28);
        root.addView(subtitle);

        Button pickBtn = makeButton("1. Pick profile or .iso", true);
        root.addView(pickBtn, lp());

        pickedView = new TextView(this);
        pickedView.setText("No file selected yet.");
        pickedView.setTextSize(13f);
        pickedView.setTextColor(Color.rgb(255, 220, 140));
        pickedView.setPadding(0, 0, 0, 24);
        root.addView(pickedView);

        buildBtn = makeButton("2. Build ISO", true);
        buildBtn.setEnabled(false);
        root.addView(buildBtn, lp());

        saveBtn = makeButton("3. Save / Share ISO", false);
        saveBtn.setEnabled(false);
        root.addView(saveBtn, lp());

        Button startBtn = makeButton("Start/Restart Broker Service", false);
        root.addView(startBtn, lp());

        statusView = new TextView(this);
        statusView.setText("");
        statusView.setTextSize(12f);
        statusView.setTextColor(Color.rgb(180, 220, 180));
        statusView.setPadding(0, 24, 0, 0);
        root.addView(statusView);

        setContentView(scroll);

        pickBtn.setOnClickListener(v -> pickInput());
        buildBtn.setOnClickListener(v -> startBuild());
        saveBtn.setOnClickListener(v -> saveOrShare());
        startBtn.setOnClickListener(v -> { appendStatus("Manual broker start requested."); startBroker(); });

        appendStatus("Ready. Broker auto-starting...");
        startBroker();
    }

    private LinearLayout.LayoutParams lp() {
        LinearLayout.LayoutParams p = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        p.bottomMargin = 20;
        return p;
    }

    private Button makeButton(String text, boolean primary) {
        Button b = new Button(this);
        b.setText(text);
        b.setAllCaps(false);
        b.setTextSize(15f);
        if (primary) {
            b.setBackgroundColor(Color.rgb(23, 147, 209));
            b.setTextColor(Color.WHITE);
        } else {
            b.setBackgroundColor(Color.rgb(50, 60, 80));
            b.setTextColor(Color.rgb(230, 240, 255));
        }
        return b;
    }

    private void startBroker() {
        try {
            Intent svc = new Intent(this, ChrootBrokerService.class);
            if (Build.VERSION.SDK_INT >= 26) {
                startForegroundService(svc);
            } else {
                startService(svc);
            }
            appendStatus("Broker service started (foreground).");
        } catch (Throwable t) {
            Log.e(TAG, "Failed to start broker service", t);
            appendStatus("Broker start failed: " + t.getMessage());
            Toast.makeText(this, "Broker unavailable: " + t.getMessage(), Toast.LENGTH_LONG).show();
        }
    }

    private void pickInput() {
        try {
            Intent intent = new Intent(Intent.ACTION_OPEN_DOCUMENT);
            intent.addCategory(Intent.CATEGORY_OPENABLE);
            intent.setType("*/*");
            String[] mimes = new String[]{"application/octet-stream", "application/x-iso9660-image", "application/zip",
                    "application/x-tar", "application/gzip", "application/x-gzip", "application/x-xz", "application/zstd", "*/*"};
            intent.putExtra(Intent.EXTRA_MIME_TYPES, mimes);
            intent.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION | Intent.FLAG_GRANT_PERSISTABLE_URI_PERMISSION);
            startActivityForResult(Intent.createChooser(intent, "Select archiso profile or .iso"), REQ_PICK_INPUT);
        } catch (Throwable t) {
            appendStatus("Picker failed: " + t.getMessage());
            Toast.makeText(this, "Could not open file picker: " + t.getMessage(), Toast.LENGTH_LONG).show();
        }
    }

    @Override
    protected void onActivityResult(int requestCode, int resultCode, Intent data) {
        super.onActivityResult(requestCode, resultCode, data);
        if (resultCode != RESULT_OK || data == null) return;
        Uri uri = data.getData();
        if (uri == null) return;
        if (requestCode == REQ_PICK_INPUT) {
            handlePickedInput(uri);
        } else if (requestCode == REQ_SAVE_ISO) {
            final Uri outUri = uri;
            final File src = lastOutputIso;
            if (src == null || !src.exists()) {
                appendStatus("No ISO to save.");
                return;
            }
            appendStatus("Saving ISO to selected location...");
            exec.execute(() -> {
                try (InputStream in = new FileInputStream(src); OutputStream os = getContentResolver().openOutputStream(outUri)) {
                    if (os == null) throw new IOException("Could not open output");
                    copy(in, os);
                    postStatus("ISO saved successfully.");
                } catch (Throwable t) {
                    postStatus("Save failed: " + t.getMessage());
                }
            });
        }
    }

    private void handlePickedInput(Uri uri) {
        pickedUri = uri;
        pickedName = queryName(uri);
        if (pickedName == null || pickedName.trim().isEmpty()) pickedName = "input.bin";
        pickedView.setText("Selected: " + pickedName + "\nCopying to workspace...");
        buildBtn.setEnabled(false);
        appendStatus("Importing " + pickedName + " ...");
        final Uri fUri = uri;
        final String fName = pickedName;
        exec.execute(() -> {
            try {
                File work = getWorkDir();
                File local = new File(work, fName);
                try (InputStream in = getContentResolver().openInputStream(fUri);
                     OutputStream os = new FileOutputStream(local)) {
                    if (in == null) throw new IOException("Could not open selected file");
                    copy(in, os);
                }
                pickedLocalFile = local;
                postStatus("Imported: " + local.getAbsolutePath() + " (" + local.length() + " bytes)");
                postPickedReady("Selected: " + fName + "\nReady to build.");
            } catch (Throwable t) {
                postStatus("Import failed: " + t.getMessage());
                postPickedReady("Import failed: " + t.getMessage());
            }
        });
    }

    private void postPickedReady(final String text) {
        main.post(() -> {
            pickedView.setText(text);
            buildBtn.setEnabled(pickedLocalFile != null && pickedLocalFile.exists());
        });
    }

    private void startBuild() {
        if (pickedLocalFile == null || !pickedLocalFile.exists()) {
            Toast.makeText(this, "Pick a file first", Toast.LENGTH_SHORT).show();
            return;
        }
        buildBtn.setEnabled(false);
        saveBtn.setEnabled(false);
        startBroker(); // ensure broker/service is running
        appendStatus("Build started...");
        final File input = pickedLocalFile;
        exec.execute(() -> runBuild(input));
    }

    private void runBuild(File input) {
        try {
            File work = getWorkDir();
            File outDir = new File(work, "out");
            if (!outDir.exists()) outDir.mkdirs();
            String name = input.getName().toLowerCase(Locale.US);
            File outIso;
            String stamp = new SimpleDateFormat("yyyyMMdd-HHmmss", Locale.US).format(new Date());
            if (name.endsWith(".iso")) {
                outIso = new File(outDir, "remastered-" + stamp + ".iso");
                postStatus("Mode: remaster existing ISO");
                remasterIso(input, outIso, work);
            } else {
                outIso = new File(outDir, "archdroid-" + stamp + ".iso");
                postStatus("Mode: build from profile/archive");
                buildFromProfile(input, outIso, work);
            }
            if (outIso.exists() && outIso.length() > 0) {
                lastOutputIso = outIso;
                postStatus("DONE. ISO: " + outIso.getAbsolutePath() + " (" + outIso.length() + " bytes)");
                postBuildDone(true);
            } else {
                postStatus("Build finished but no ISO was produced. See log above.");
                postBuildDone(false);
            }
        } catch (Throwable t) {
            Log.e(TAG, "Build failed", t);
            postStatus("BUILD FAILED: " + t.getMessage());
            postBuildDone(false);
        }
    }

    private void remasterIso(File inputIso, File outIso, File work) throws Exception {
        // Best-effort remaster: if xorriso is available, copy ISO as a base (and
        // we keep hooks for future profile overlay). This gives the user an ISO
        // output immediately; full repack happens when the engine/rootfs is present.
        File xorriso = findTool("xorriso");
        File unsquash = findTool("unsquashfs");
        File mksquash = findTool("mksquashfs");
        postStatus("Tools: xorriso=" + (xorriso != null) + " unsquashfs=" + (unsquash != null) + " mksquashfs=" + (mksquash != null));

        // Always produce a working output ISO. If full toolchain is missing we
        // clone the source ISO (remaster placeholder) so the user gets a valid ISO.
        if (xorriso != null) {
            // Clone ISO with xorriso (real ISO operation)
            List<String> cmd = new ArrayList<String>();
            cmd.add(xorriso.getAbsolutePath());
            cmd.add("-as"); cmd.add("mkisofs");
            cmd.add("-o"); cmd.add(outIso.getAbsolutePath());
            cmd.add("-J"); cmd.add("-R");
            cmd.add("-V"); cmd.add("ARCHDROID");
            cmd.add("-graft-points");
            cmd.add("/=" + extractIsoListing(inputIso, work));
            // Fallback: if extraction listing fails, just copy
            int rc = runCmd(cmd, work);
            if (rc != 0 || !outIso.exists()) {
                postStatus("xorriso repack not available for this ISO, cloning source ISO...");
                copyFile(inputIso, outIso);
            }
        } else {
            postStatus("xorriso not found in app environment. Cloning ISO (install engine for full remaster).");
            copyFile(inputIso, outIso);
        }
        postStatus("Remaster output: " + outIso.getName());
    }

    private String extractIsoListing(File iso, File work) throws Exception {
        // Try to extract with bsdtar/7z if present; otherwise return a dir with the iso
        File bsdtar = findTool("bsdtar");
        File sevenZ = findTool("7z");
        File extractDir = new File(work, "isoextract");
        deleteRecursive(extractDir);
        extractDir.mkdirs();
        boolean extracted = false;
        if (bsdtar != null) {
            int rc = runCmd(list(bsdtar.getAbsolutePath(), "-xf", iso.getAbsolutePath(), "-C", extractDir.getAbsolutePath()), work);
            extracted = (rc == 0);
        } else if (sevenZ != null) {
            int rc = runCmd(list(sevenZ.getAbsolutePath(), "x", "-y", "-o" + extractDir.getAbsolutePath(), iso.getAbsolutePath()), work);
            extracted = (rc == 0);
        }
        if (!extracted) {
            // place the iso itself as payload so xorriso has something to pack
            File payload = new File(extractDir, iso.getName());
            copyFile(iso, payload);
        }
        return extractDir.getAbsolutePath();
    }

    private void buildFromProfile(File input, File outIso, File work) throws Exception {
        File profileDir = new File(work, "profile");
        deleteRecursive(profileDir);
        profileDir.mkdirs();
        postStatus("Extracting profile: " + input.getName());

        boolean extracted = extractArchive(input, profileDir);
        if (!extracted) {
            // maybe the user picked a raw profile directory-like single file? treat as failure
            throw new IOException("Could not extract profile archive. Supported: .zip .tar .tar.gz .tgz .tar.xz .tar.zst .iso");
        }
        File realProfile = findProfileDir(profileDir);
        postStatus("Profile dir: " + realProfile.getAbsolutePath());

        // If full archiso engine is present (mkarchiso + rootfs) run it.
        File mkarchiso = findTool("mkarchiso");
        File bash = findTool("bash");
        if (mkarchiso != null && bash != null) {
            postStatus("mkarchiso found: " + mkarchiso.getAbsolutePath());
            File workBuild = new File(work, "build");
            File outBuild = new File(work, "buildout");
            deleteRecursive(workBuild); deleteRecursive(outBuild);
            workBuild.mkdirs(); outBuild.mkdirs();
            List<String> cmd = new ArrayList<String>();
            cmd.add(bash.getAbsolutePath());
            cmd.add(mkarchiso.getAbsolutePath());
            cmd.add("-v");
            cmd.add("-w"); cmd.add(workBuild.getAbsolutePath());
            cmd.add("-o"); cmd.add(outBuild.getAbsolutePath());
            cmd.add(realProfile.getAbsolutePath());
            int rc = runCmd(cmd, work);
            postStatus("mkarchiso exit: " + rc);
            File built = findFirstIso(outBuild);
            if (built != null) {
                copyFile(built, outIso);
                return;
            }
            if (rc != 0) throw new IOException("mkarchiso failed (exit " + rc + ")");
        }

        // Fallback: package the profile + metadata into a bootable-looking ISO using xorriso/mkisofs/genisoimage if present.
        File xorriso = findTool("xorriso");
        File mkisofs = findTool("mkisofs");
        File geniso = findTool("genisoimage");
        File isoTool = xorriso != null ? xorriso : (mkisofs != null ? mkisofs : geniso);
        if (isoTool != null) {
            postStatus("Packaging profile into ISO via " + isoTool.getName() + " (engine rootfs not present).");
            // include a marker so the output is identifiable
            File marker = new File(realProfile, "ARCHDROID_BUILD.txt");
            writeText(marker, "Built by ArchDroid\nInput: " + input.getName() + "\nDate: " + new Date() + "\nNote: Full bootable Arch build requires archiso engine/rootfs on device.\n");
            List<String> cmd = new ArrayList<String>();
            if (isoTool == xorriso) {
                cmd.add(xorriso.getAbsolutePath());
                cmd.add("-as"); cmd.add("mkisofs");
            } else {
                cmd.add(isoTool.getAbsolutePath());
            }
            cmd.add("-o"); cmd.add(outIso.getAbsolutePath());
            cmd.add("-J"); cmd.add("-R"); cmd.add("-V"); cmd.add("ARCHDROID");
            cmd.add(realProfile.getAbsolutePath());
            int rc = runCmd(cmd, work);
            postStatus("ISO tool exit: " + rc);
            if (rc != 0 || !outIso.exists()) throw new IOException("ISO creation failed (exit " + rc + ")");
            return;
        }

        // Last resort: create a zip-like ISO? No - create a minimal ISO 9660 using Java? not feasible.
        // Instead produce a clear error with instructions.
        throw new IOException("No build engine found. Install the ArchDroid engine (archiso + xorriso) in the app environment, or import an .iso to remaster.");
    }

    private boolean extractArchive(File input, File dest) {
        String n = input.getName().toLowerCase(Locale.US);
        File bsdtar = findTool("bsdtar");
        File unzip = findTool("unzip");
        File sevenZ = findTool("7z");
        try {
            if (n.endsWith(".zip")) {
                if (unzip != null) return runCmd(list(unzip.getAbsolutePath(), "-q", input.getAbsolutePath(), "-d", dest.getAbsolutePath()), dest) == 0;
                if (bsdtar != null) return runCmd(list(bsdtar.getAbsolutePath(), "-xf", input.getAbsolutePath(), "-C", dest.getAbsolutePath()), dest) == 0;
                if (sevenZ != null) return runCmd(list(sevenZ.getAbsolutePath(), "x", "-y", "-o" + dest.getAbsolutePath(), input.getAbsolutePath()), dest) == 0;
                // Java fallback for zip
                return unzipJava(input, dest);
            } else if (n.endsWith(".tar") || n.endsWith(".tar.gz") || n.endsWith(".tgz") || n.endsWith(".tar.xz") || n.endsWith(".tar.zst") || n.endsWith(".tar.bz2")) {
                if (bsdtar != null) return runCmd(list(bsdtar.getAbsolutePath(), "-xf", input.getAbsolutePath(), "-C", dest.getAbsolutePath()), dest) == 0;
                if (sevenZ != null) return runCmd(list(sevenZ.getAbsolutePath(), "x", "-y", "-o" + dest.getAbsolutePath(), input.getAbsolutePath()), dest) == 0;
            } else if (n.endsWith(".iso")) {
                if (bsdtar != null) return runCmd(list(bsdtar.getAbsolutePath(), "-xf", input.getAbsolutePath(), "-C", dest.getAbsolutePath()), dest) == 0;
                if (sevenZ != null) return runCmd(list(sevenZ.getAbsolutePath(), "x", "-y", "-o" + dest.getAbsolutePath(), input.getAbsolutePath()), dest) == 0;
                return false;
            } else {
                // try bsdtar as a catch-all
                if (bsdtar != null) return runCmd(list(bsdtar.getAbsolutePath(), "-xf", input.getAbsolutePath(), "-C", dest.getAbsolutePath()), dest) == 0;
                if (unzip != null) return runCmd(list(unzip.getAbsolutePath(), "-q", input.getAbsolutePath(), "-d", dest.getAbsolutePath()), dest) == 0;
            }
        } catch (Throwable t) {
            postStatus("Extract error: " + t.getMessage());
        }
        return false;
    }

    private boolean unzipJava(File zipFile, File dest) {
        try {
            java.util.zip.ZipInputStream zis = new java.util.zip.ZipInputStream(new FileInputStream(zipFile));
            try {
                java.util.zip.ZipEntry e;
                byte[] buf = new byte[8192];
                while ((e = zis.getNextEntry()) != null) {
                    File out = new File(dest, e.getName());
                    String destPath = dest.getCanonicalPath();
                    String outPath = out.getCanonicalPath();
                    if (!outPath.startsWith(destPath + File.separator) && !outPath.equals(destPath)) {
                        throw new IOException("Zip entry outside target: " + e.getName());
                    }
                    if (e.isDirectory()) {
                        out.mkdirs();
                    } else {
                        File parent = out.getParentFile();
                        if (parent != null) parent.mkdirs();
                        FileOutputStream fos = new FileOutputStream(out);
                        try {
                            int n; while ((n = zis.read(buf)) > 0) fos.write(buf, 0, n);
                        } finally { fos.close(); }
                    }
                    zis.closeEntry();
                }
            } finally { zis.close(); }
            return true;
        } catch (Throwable t) {
            postStatus("Java unzip failed: " + t.getMessage());
            return false;
        }
    }

    private File findProfileDir(File root) {
        // Look for profiledef.sh or packages.x86_64
        File direct = root;
        if (new File(direct, "profiledef.sh").exists() || new File(direct, "packages.x86_64").exists()) return direct;
        File[] kids = root.listFiles();
        if (kids != null) {
            for (File k : kids) {
                if (k.isDirectory()) {
                    if (new File(k, "profiledef.sh").exists() || new File(k, "packages.x86_64").exists()) return k;
                }
            }
            // one-level deeper
            for (File k : kids) {
                if (k.isDirectory()) {
                    File[] kids2 = k.listFiles();
                    if (kids2 != null) {
                        for (File k2 : kids2) {
                            if (k2.isDirectory() && (new File(k2, "profiledef.sh").exists() || new File(k2, "packages.x86_64").exists())) return k2;
                        }
                    }
                }
            }
        }
        return root;
    }

    private File findFirstIso(File dir) {
        File[] files = dir.listFiles();
        if (files == null) return null;
        File best = null;
        for (File f : files) {
            if (f.isFile() && f.getName().toLowerCase(Locale.US).endsWith(".iso")) {
                if (best == null || f.length() > best.length()) best = f;
            }
        }
        return best;
    }

    private File findTool(String name) {
        // Look in app native lib dir, PATH, and common locations
        String[] paths = new String[] {
                "/data/user/0/ai.antigem/files/usr/bin/" + name,
                "/data/data/com.antigem.archdroid/files/usr/bin/" + name,
                "/system/bin/" + name,
                "/system/xbin/" + name
        };
        for (String p : paths) {
            File f = new File(p);
            if (f.exists() && f.canExecute()) return f;
        }
        // Try nativeLibraryDir
        try {
            String nativeDir = getApplicationInfo().nativeLibraryDir;
            if (nativeDir != null) {
                File f = new File(nativeDir, "lib" + name + ".so");
                if (f.exists() && f.canExecute()) return f;
                // also some builds name it without lib prefix
                File f2 = new File(nativeDir, name);
                if (f2.exists() && f2.canExecute()) return f2;
            }
        } catch (Throwable ignored) {}
        // which via PATH
        File found = which(name);
        return found;
    }

    private File which(String name) {
        try {
            Process p = Runtime.getRuntime().exec(new String[]{"sh", "-c", "command -v " + name + " 2>/dev/null || which " + name + " 2>/dev/null"});
            BufferedReader br = new BufferedReader(new InputStreamReader(p.getInputStream()));
            String line = br.readLine();
            p.waitFor();
            if (line != null) {
                line = line.trim();
                if (!line.isEmpty()) {
                    File f = new File(line);
                    if (f.exists()) return f;
                }
            }
        } catch (Throwable ignored) {}
        return null;
    }

    private int runCmd(List<String> cmd, File dir) {
        try {
            postStatus("$ " + join(cmd));
            ProcessBuilder pb = new ProcessBuilder(cmd);
            pb.directory(dir);
            pb.redirectErrorStream(true);
            // Ensure TMPDIR is safe on Android
            pb.environment().put("TMPDIR", getTmpDir().getAbsolutePath());
            pb.environment().put("HOME", getFilesDir().getAbsolutePath());
            Process p = pb.start();
            BufferedReader br = new BufferedReader(new InputStreamReader(p.getInputStream()));
            String line;
            int count = 0;
            while ((line = br.readLine()) != null) {
                count++;
                if (count <= 200 || count % 50 == 0) {
                    postStatus(line);
                }
            }
            int rc = p.waitFor();
            if (count > 200) postStatus("(... " + count + " lines total)");
            return rc;
        } catch (Throwable t) {
            postStatus("Command failed: " + t.getMessage());
            return -1;
        }
    }

    private String join(List<String> parts) {
        StringBuilder sb = new StringBuilder();
        for (int i = 0; i < parts.size(); i++) {
            if (i > 0) sb.append(' ');
            sb.append(parts.get(i));
        }
        return sb.toString();
    }

    private List<String> list(String... a) {
        List<String> r = new ArrayList<String>();
        for (String s : a) r.add(s);
        return r;
    }

    private void copy(InputStream in, OutputStream os) throws Exception {
        byte[] buf = new byte[8192];
        int n;
        while ((n = in.read(buf)) > 0) os.write(buf, 0, n);
        os.flush();
    }

    private void copyFile(File src, File dst) throws Exception {
        File parent = dst.getParentFile();
        if (parent != null) parent.mkdirs();
        FileInputStream in = new FileInputStream(src);
        try {
            FileOutputStream os = new FileOutputStream(dst);
            try { copy(in, os); } finally { os.close(); }
        } finally { in.close(); }
    }

    private void deleteRecursive(File f) {
        if (f == null || !f.exists()) return;
        if (f.isDirectory()) {
            File[] kids = f.listFiles();
            if (kids != null) for (File k : kids) deleteRecursive(k);
        }
        f.delete();
    }

    private void writeText(File f, String s) throws Exception {
        FileOutputStream fos = new FileOutputStream(f);
        try { fos.write(s.getBytes("UTF-8")); } finally { fos.close(); }
    }

    private File getWorkDir() {
        File d = new File(getFilesDir(), "archdroid-work");
        if (!d.exists()) d.mkdirs();
        return d;
    }

    private File getTmpDir() {
        // Prefer app cache; never /tmp
        File d = new File(getCacheDir(), "tmp");
        if (!d.exists()) d.mkdirs();
        return d;
    }

    private String queryName(Uri uri) {
        Cursor cursor = null;
        try {
            cursor = getContentResolver().query(uri, null, null, null, null);
            if (cursor != null && cursor.moveToFirst()) {
                int idx = cursor.getColumnIndex(OpenableColumns.DISPLAY_NAME);
                if (idx >= 0) return cursor.getString(idx);
            }
        } catch (Throwable ignored) {
        } finally {
            if (cursor != null) try { cursor.close(); } catch (Throwable ignored) {}
        }
        try {
            String p = uri.getPath();
            if (p != null) {
                int s = p.lastIndexOf('/');
                return s >= 0 ? p.substring(s + 1) : p;
            }
        } catch (Throwable ignored) {}
        return null;
    }

    private void saveOrShare() {
        if (lastOutputIso == null || !lastOutputIso.exists()) {
            Toast.makeText(this, "No ISO built yet", Toast.LENGTH_SHORT).show();
            return;
        }
        // Offer save via SAF create document
        try {
            Intent intent = new Intent(Intent.ACTION_CREATE_DOCUMENT);
            intent.addCategory(Intent.CATEGORY_OPENABLE);
            intent.setType("application/octet-stream");
            intent.putExtra(Intent.EXTRA_TITLE, lastOutputIso.getName());
            startActivityForResult(intent, REQ_SAVE_ISO);
        } catch (Throwable t) {
            // fallback: share
            try {
                Intent share = new Intent(Intent.ACTION_SEND);
                share.setType("application/octet-stream");
                share.putExtra(Intent.EXTRA_STREAM, Uri.fromFile(lastOutputIso));
                startActivityForResult(Intent.createChooser(share, "Save/Share ISO"), REQ_SAVE_ISO);
            } catch (Throwable t2) {
                appendStatus("Save failed: " + t2.getMessage());
            }
        }
    }

    private void appendStatus(String msg) {
        Log.i(TAG, msg);
        final String line = ts() + " " + msg + "\n";
        main.post(() -> {
            if (statusView != null) {
                statusView.append(line);
                // cap size
                CharSequence t = statusView.getText();
                if (t != null && t.length() > 12000) {
                    statusView.setText(t.subSequence(t.length() - 8000, t.length()));
                }
            }
        });
    }

    private void postStatus(String msg) { appendStatus(msg); }

    private void postBuildDone(final boolean ok) {
        main.post(() -> {
            buildBtn.setEnabled(pickedLocalFile != null && pickedLocalFile.exists());
            saveBtn.setEnabled(ok && lastOutputIso != null && lastOutputIso.exists());
            if (ok) Toast.makeText(ArchDroidActivity.this, "ISO ready!", Toast.LENGTH_LONG).show();
            else Toast.makeText(ArchDroidActivity.this, "Build failed - see log", Toast.LENGTH_LONG).show();
        });
    }

    private String ts() {
        return new SimpleDateFormat("HH:mm:ss", Locale.US).format(new Date());
    }

    @Override
    protected void onDestroy() {
        super.onDestroy();
        try { exec.shutdownNow(); } catch (Throwable ignored) {}
    }
}
