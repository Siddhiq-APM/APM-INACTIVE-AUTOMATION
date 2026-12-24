package com.apmia.phone

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.Service
import android.content.Intent
import android.os.IBinder
import kotlin.concurrent.thread

/** Asks the server for a job every 15 seconds, checks it, sends the SMS, waits up to 90 seconds for the device's own SMS answer and reports back. One job at a time. */
class PollService : Service() {
    @Volatile private var stop = false

    override fun onBind(i: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        val nm = getSystemService(NotificationManager::class.java)
        nm.createNotificationChannel(NotificationChannel("apmia", "APM IA Phone", NotificationManager.IMPORTANCE_LOW))
        startForeground(1, Notification.Builder(this, "apmia").setContentTitle("APM IA Phone is running").setContentText("Waiting for SMS commands").setSmallIcon(android.R.drawable.stat_notify_sync).build())
        val store = Store(this); store.running = true
        thread(name = "apmia-poll") {
            val api = Api(store.address, store.pin, store.token)
            while (!stop) {
                try {
                    api.next()?.let { handle(api, it) }
                    status("Connected " + java.text.DateFormat.getTimeInstance().format(java.util.Date()))
                } catch (e: Exception) { status("Server not reachable: " + (e.message ?: e.javaClass.simpleName)) }
                Thread.sleep(15000)
            }
        }
        return START_STICKY
    }

    private fun handle(api: Api, job: Job) {
        if (!Rules.commandOk(job.text) || !Rules.numberOk(job.to)) { api.result(job.id, false, "The phone refused this command."); return }
        val started = System.currentTimeMillis()
        try { Sender.send(this, job.to, job.text) } catch (e: Exception) { api.result(job.id, false, "Could not send: " + e.javaClass.simpleName); return }
        var reply: String? = null
        val until = started + 90000
        while (reply == null && System.currentTimeMillis() < until) { Thread.sleep(2000); reply = Replies.since(job.to, started) }
        api.result(job.id, true, reply ?: "")
    }

    private fun status(text: String) { getSharedPreferences("apmia", MODE_PRIVATE).edit().putString("status", text).apply() }

    override fun onDestroy() { stop = true; Store(this).running = false; super.onDestroy() }
}
