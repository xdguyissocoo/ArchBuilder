package com.antigem.archdroid;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.app.Service;
import android.content.Intent;
import android.os.Build;
import android.os.IBinder;
import android.util.Log;

import java.io.File;
import java.io.FileWriter;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.InetAddress;
import java.net.ServerSocket;
import java.net.Socket;
import java.nio.ByteBuffer;
import java.util.concurrent.atomic.AtomicBoolean;

/**
 * Foreground service implementing the ChrootBroker ServerSocket.
 * Listens on 127.0.0.1:ephemeral_port and handles the frame protocol for
 * guest proot-exec clients. Fully defensive: any broker error is logged and
 * the service stops cleanly rather than crashing the app.
 */
public class ChrootBrokerService extends Service {

    private static final String TAG = "ChrootBrokerService";
    private static final String CHANNEL_ID = "archdroid_broker";
    private static final int NOTIF_ID = 1001;

    // Host-side tool root inside the build environment. On a real device this
    // path is created by the app's asset extraction; failures are non-fatal.
    private static final String OUTER_ROOT =
            "/data/user/0/ai.antigem/files/home/archeron-build/arch/root.x86_64";

    private ServerSocket brokerServerSocket;
    private final AtomicBoolean running = new AtomicBoolean(false);
    private Thread brokerThread;

    @Override
    public void onCreate() {
        super.onCreate();
        Log.i(TAG, "ChrootBrokerService onCreate");
        createChannel();
        startAsForeground("ArchDroid broker initializing...");
    }

    @Override
    public int onStartCommand(Intent intent, int flags, int startId) {
        Log.i(TAG, "ChrootBrokerService onStartCommand");
        startAsForeground("ArchDroid broker running");
        if (brokerThread == null || !brokerThread.isAlive()) {
            brokerThread = new Thread(this::brokerLoop, "archdroid-broker");
            brokerThread.start();
        }
        return START_STICKY;
    }

    private void createChannel() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            try {
                NotificationChannel ch = new NotificationChannel(
                        CHANNEL_ID, "ArchDroid Broker",
                        NotificationManager.IMPORTANCE_LOW);
                ch.setDescription("Chroot broker for ISO builds");
                NotificationManager nm = getSystemService(NotificationManager.class);
                if (nm != null) nm.createNotificationChannel(ch);
            } catch (Throwable t) {
                Log.w(TAG, "createChannel failed: " + t.getMessage());
            }
        }
    }

    private void startAsForeground(String text) {
        try {
            Intent openIntent = new Intent(this, ArchDroidActivity.class);
            int piFlags = PendingIntent.FLAG_UPDATE_CURRENT;
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) {
                piFlags |= PendingIntent.FLAG_IMMUTABLE;
            }
            PendingIntent pi = PendingIntent.getActivity(this, 0, openIntent, piFlags);

            Notification.Builder b;
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                b = new Notification.Builder(this, CHANNEL_ID);
            } else {
                b = new Notification.Builder(this);
            }
            Notification n = b.setContentTitle("ArchDroid")
                    .setContentText(text)
                    .setSmallIcon(android.R.drawable.stat_sys_download)
                    .setContentIntent(pi)
                    .setOngoing(true)
                    .build();

            if (Build.VERSION.SDK_INT >= 29) {
                startForeground(NOTIF_ID, n,
                        android.content.pm.ServiceInfo.FOREGROUND_SERVICE_TYPE_DATA_SYNC);
            } else {
                startForeground(NOTIF_ID, n);
            }
        } catch (Throwable t) {
            // If foreground promotion is denied (e.g. missing permission on a
            // strict ROM), keep the service alive as a plain started service.
            Log.e(TAG, "startForeground failed, continuing without notification", t);
        }
    }

    private void brokerLoop() {
        running.set(true);
        try {
            brokerServerSocket = new ServerSocket(0, 50,
                    InetAddress.getByAddress(new byte[]{127, 0, 0, 1}));
            int port = brokerServerSocket.getLocalPort();
            Log.i(TAG, "Broker listening on 127.0.0.1:" + port);
            startAsForeground("Broker on 127.0.0.1:" + port);

            // Best-effort port file write (path may not exist on end-user devices).
            try {
                File portFile = new File(OUTER_ROOT, "tmp/.proot-chroot.port");
                File parent = portFile.getParentFile();
                if (parent != null) parent.mkdirs();
                try (FileWriter fw = new FileWriter(portFile)) {
                    fw.write(String.valueOf(port));
                    fw.flush();
                }
            } catch (IOException e) {
                Log.w(TAG, "Port file write skipped: " + e.getMessage());
            }

            while (running.get()) {
                try {
                    Socket client = brokerServerSocket.accept();
                    handleClient(client);
                } catch (IOException e) {
                    if (running.get()) {
                        Log.w(TAG, "Accept error: " + e.getMessage());
                    }
                }
            }
        } catch (Throwable t) {
            Log.e(TAG, "Broker loop fatal", t);
        } finally {
            try {
                if (brokerServerSocket != null) brokerServerSocket.close();
            } catch (IOException ignored) {
            }
            running.set(false);
            stopSelf();
        }
    }

    private void handleClient(Socket client) {
        try {
            OutputStream out = client.getOutputStream();
            InputStream in = client.getInputStream();

            byte[] hdr = new byte[5];
            int br = 0;
            while (br < 5) {
                int r = in.read(hdr, br, 5 - br);
                if (r < 0) return;
                br += r;
            }
            int type = hdr[0] & 0xFF;
            int payloadLen = ((hdr[1] & 0xFF) << 24) | ((hdr[2] & 0xFF) << 16)
                    | ((hdr[3] & 0xFF) << 8) | (hdr[4] & 0xFF);
            if (payloadLen < 0 || payloadLen > 64 * 1024 * 1024) {
                sendExit(client, 125);
                return;
            }

            byte[] payload = new byte[payloadLen];
            int pr = 0;
            while (pr < payloadLen) {
                int r = in.read(payload, pr, payloadLen - pr);
                if (r < 0) return;
                pr += r;
            }

            if (type == 0x00) {
                Reader rdr = new Reader(payload);
                String rootDir = rdr.s();
                String cwd = rdr.s();
                String userspec = rdr.s();
                int envc = rdr.u32();
                for (int i = 0; i < envc; i++) rdr.s(); // env entries (unused here)
                int argc = rdr.u32();
                for (int i = 0; i < argc; i++) rdr.s(); // argv (unused here)

                Log.i(TAG, "Init root=" + rootDir + " cwd=" + cwd
                        + " user=" + userspec + " envc=" + envc + " argc=" + argc);

                // The actual proot spawn is performed by the guest-side
                // proot-exec helper; the broker currently acknowledges init.
                sendExit(client, 0);
            } else {
                sendExit(client, 125);
            }
        } catch (Throwable t) {
            Log.w(TAG, "Client handler error: " + t.getMessage());
        } finally {
            try {
                client.close();
            } catch (IOException ignored) {
            }
        }
    }

    private void sendExit(Socket client, int code) throws IOException {
        ByteBuffer bb = ByteBuffer.allocate(5);
        bb.put((byte) 0x12);
        bb.putInt(code);
        client.getOutputStream().write(bb.array());
        client.getOutputStream().flush();
    }

    @Override
    public void onDestroy() {
        running.set(false);
        try {
            if (brokerServerSocket != null) brokerServerSocket.close();
        } catch (IOException ignored) {
        }
        super.onDestroy();
    }

    @Override
    public IBinder onBind(Intent intent) {
        return null;
    }

    private static final class Reader {
        private final byte[] data;
        private int pos;

        Reader(byte[] data) {
            this.data = data;
            this.pos = 0;
        }

        int u32() {
            if (pos + 4 > data.length) return 0;
            int v = ((data[pos] & 0xFF) << 24) | ((data[pos + 1] & 0xFF) << 16)
                    | ((data[pos + 2] & 0xFF) << 8) | (data[pos + 3] & 0xFF);
            pos += 4;
            return v;
        }

        String s() {
            int n = u32();
            if (n < 0 || pos + n > data.length) return "";
            byte[] b = new byte[n];
            System.arraycopy(data, pos, b, 0, n);
            pos += n;
            return new String(b, java.nio.charset.StandardCharsets.UTF_8);
        }
    }
}
