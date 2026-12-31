package com.antigem.archdroid;

import android.app.Activity;
import android.content.Intent;
import android.graphics.Color;
import android.os.Bundle;
import android.util.Log;
import android.view.Gravity;
import android.view.ViewGroup;
import android.widget.Button;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;
import android.widget.Toast;

/**
 * ArchDroid launcher activity. Shows a simple status UI and starts the
 * ChrootBrokerService in the background. All service starts are wrapped so a
 * broker failure can never take down the UI.
 */
public class ArchDroidActivity extends Activity {

    private static final String TAG = "ArchDroid";
    private TextView statusView;

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        Log.i(TAG, "ArchDroid activity created");

        // Build the UI programmatically so we don't depend on compiled resources.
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
        title.setPadding(0, 0, 0, 16);
        root.addView(title);

        TextView subtitle = new TextView(this);
        subtitle.setText("Build & remaster Arch Linux ISOs on Android");
        subtitle.setTextSize(15f);
        subtitle.setTextColor(Color.rgb(200, 210, 230));
        subtitle.setPadding(0, 0, 0, 32);
        root.addView(subtitle);

        statusView = new TextView(this);
        statusView.setText("Ready.\nBroker service will start in the background.\n");
        statusView.setTextSize(14f);
        statusView.setTextColor(Color.rgb(180, 220, 180));
        statusView.setPadding(0, 0, 0, 32);
        root.addView(statusView);

        Button startBtn = new Button(this);
        startBtn.setText("Start Broker Service");
        startBtn.setAllCaps(false);
        LinearLayout.LayoutParams btnLp = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT,
                ViewGroup.LayoutParams.WRAP_CONTENT);
        btnLp.bottomMargin = 24;
        root.addView(startBtn, btnLp);

        Button infoBtn = new Button(this);
        infoBtn.setText("About / Engine Info");
        infoBtn.setAllCaps(false);
        root.addView(infoBtn, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT,
                ViewGroup.LayoutParams.WRAP_CONTENT));

        setContentView(scroll);

        startBtn.setOnClickListener(v -> startBroker());
        infoBtn.setOnClickListener(v -> {
            String info = "ArchDroid v1.0\n"
                    + "Package: com.antigem.archdroid\n"
                    + "minSdk 24 / targetSdk 30\n\n"
                    + "Engine: PRoot + QEMU x86_64 user-mode\n"
                    + "Broker: 127.0.0.1 ephemeral TCP\n"
                    + "Build: mkarchiso inside Arch rootfs\n\n"
                    + "Pick an archiso profile folder or .iso archive\n"
                    + "from the build screen (full UI in next update).";
            new android.app.AlertDialog.Builder(this)
                    .setTitle("About ArchDroid")
                    .setMessage(info)
                    .setPositiveButton("OK", null)
                    .show();
        });

        // Auto-start the broker, but never let a failure crash the activity.
        startBroker();
    }

    private void startBroker() {
        try {
            Intent svc = new Intent(this, ChrootBrokerService.class);
            if (android.os.Build.VERSION.SDK_INT >= 26) {
                startForegroundService(svc);
            } else {
                startService(svc);
            }
            if (statusView != null) {
                statusView.append("Broker start requested...\n");
            }
            Toast.makeText(this, "ArchDroid broker starting", Toast.LENGTH_SHORT).show();
        } catch (Throwable t) {
            Log.e(TAG, "Failed to start broker service", t);
            if (statusView != null) {
                statusView.append("Broker start failed: " + t.getMessage() + "\n");
            }
            Toast.makeText(this, "Broker unavailable: " + t.getMessage(),
                    Toast.LENGTH_LONG).show();
        }
    }
}
