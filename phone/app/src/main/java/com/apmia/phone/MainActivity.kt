package com.apmia.phone

import android.Manifest
import android.app.Activity
import android.content.Intent
import android.os.Bundle
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.TextView
import kotlin.concurrent.thread

/** One plain screen: the relay address and fingerprint, the pairing code from Settings > SMS phone on the PC, then Start. */
class MainActivity : Activity() {
    override fun onCreate(b: Bundle?) {
        super.onCreate(b)
        requestPermissions(arrayOf(Manifest.permission.SEND_SMS, Manifest.permission.RECEIVE_SMS, Manifest.permission.POST_NOTIFICATIONS), 1)
        val store = Store(this)
        val col = LinearLayout(this).apply { orientation = LinearLayout.VERTICAL; setPadding(40, 60, 40, 40) }
        fun field(hint: String, value: String) = EditText(this).apply { this.hint = hint; setText(value); setSingleLine(true) }.also { col.addView(it) }
        val msg = TextView(this)
        val address = field("Relay address, e.g. https://78.46.190.117:50201", store.address)
        val pin = field("Certificate fingerprint (SHA-256)", store.pin)
        val code = field("Pairing code", "")
        val name = field("Phone name", "Office phone")
        col.addView(Button(this).apply {
            text = "Pair"; setOnClickListener {
                store.address = address.text.toString().trim(); store.pin = pin.text.toString().trim()
                thread { runCatching { Api(store.address, store.pin).pair(code.text.toString().trim(), name.text.toString().trim()) }
                    .onSuccess { store.token = it; runOnUiThread { msg.text = "Paired." } }
                    .onFailure { e -> runOnUiThread { msg.text = e.message ?: "Could not pair." } } }
            }
        })
        col.addView(Button(this).apply { text = "Start"; setOnClickListener { if (store.paired) { startForegroundService(Intent(this@MainActivity, PollService::class.java)); msg.text = "Started." } else msg.text = "Pair first." } })
        col.addView(Button(this).apply { text = "Stop"; setOnClickListener { stopService(Intent(this@MainActivity, PollService::class.java)); msg.text = "Stopped." } })
        col.addView(msg)
        col.addView(TextView(this).apply { text = getSharedPreferences("apmia", MODE_PRIVATE).getString("status", "") })
        setContentView(col)
    }
}
