package com.apmia.phone

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.Service
import android.content.Intent
import android.os.IBinder
import kotlin.concurrent.thread

/** Asks the server for a job every 15 seconds, checks it, sends the SMS, waits up to 90 seconds for the device's own SMS answer and reports back. One job at a time. */
/** The last 40 things that happened (jobs, errors, crashes) with the time, newest first. Never the command text or a number. */
object EventLog {
    fun add(c: android.content.Context, text: String) {
        val p = c.getSharedPreferences("apmia", android.content.Context.MODE_PRIVATE)
        val line = java.text.DateFormat.getTimeInstance().format(java.util.Date()) + " " + text
        p.edit().putString("log", (listOf(line) + (p.getString("log", "") ?: "").lines().filter { it.isNotEmpty() }).take(40).joinToString("\n")).apply()
    }
}

class PollService : Service() {
    @Volatile private var stop = false
    private var worker: Thread? = null
    private var wake: android.os.PowerManager.WakeLock? = null

    override fun onBind(i: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        val nm = getSystemService(NotificationManager::class.java)
        nm.createNotificationChannel(NotificationChannel("apmia", "APM IA Phone", NotificationManager.IMPORTANCE_LOW))
        startForeground(1, Notification.Builder(this, "apmia").setContentTitle("APM IA Phone is running").setContentText("Waiting for SMS commands").setSmallIcon(android.R.drawable.stat_notify_sync).build())
        val store = Store(this); store.running = true
        val before = Thread.getDefaultUncaughtExceptionHandler()
        Thread.setDefaultUncaughtExceptionHandler { t, e -> EventLog.add(this, "CRASH in the phone app: " + e.javaClass.simpleName + " " + (e.message ?: "")); before?.uncaughtException(t, e) }
        EventLog.add(this, "Service started")
        if (worker != null) return START_STICKY // Start pressed twice: one loop only
        // Keeps the CPU awake while the screen is off, so a locked phone still fetches and sends. The notification above keeps Android from stopping the service.
        wake = getSystemService(android.os.PowerManager::class.java).newWakeLock(android.os.PowerManager.PARTIAL_WAKE_LOCK, "apmia:poll").apply { setReferenceCounted(false); acquire() }
        worker = thread(name = "apmia-poll") {
            var api = Api(store.address, store.pin, store.token)
            var using = store.token + store.address + store.pin
            var busyUntil = 0L; var nextPoll = 0L
            while (!stop) {
                // Late answers from devices are reported as they arrive (up to 10 minutes), while the next jobs keep going out.
                checkPending(api)
                if (System.currentTimeMillis() < nextPoll) { Thread.sleep(1000); continue }
                // Pairing again while the service runs gives a new token: pick it up here instead of asking with the old one for ever ("not paired").
                if (store.token + store.address + store.pin != using) { api = Api(store.address, store.pin, store.token); using = store.token + store.address + store.pin; EventLog.add(this, "New pairing picked up") }
                try {
                    status("Asking the server for a job…")
                    val job = api.next()
                    if (job != null) { status("Fetched job ${job.id}, sending it"); handle(api, job); busyUntil = System.currentTimeMillis() + 60000 }
                    status("Connected to the relay. Waiting for a job. Last check " + java.text.DateFormat.getTimeInstance().format(java.util.Date()))
                } catch (e: Exception) {
                    val m = e.message ?: e.javaClass.simpleName
                    val s = if (m.contains("not paired")) "This phone is not paired on the PC (any more). Open the app and pair again." else "Server not reachable: $m"
                    if (getSharedPreferences("apmia", MODE_PRIVATE).getString("status", "") != s) EventLog.add(this, s)
                    status(s)
                }
                // Busy (a batch is going out): ask again after 5 s, the server hands out one SMS per 5 s. Quiet: every 15 s.
                nextPoll = System.currentTimeMillis() + if (System.currentTimeMillis() < busyUntil) 5000 else 15000
            }
        }
        return START_STICKY
    }

    private fun handle(api: Api, job: Job) {
        last("job ${job.id} received")
        if (!Rules.commandOk(job.text) || !Rules.numberOk(job.to)) { last("job ${job.id} refused by the phone's rules"); report(api, job.id, false, "The phone refused this command."); return }
        val started = System.currentTimeMillis()
        val sub = Store(this).simSub
        val sim = simName(sub)
        val e0 = Entry(job.id, job.imei, job.label, job.who, Rules.mask(job.text), Rules.last4(job.to), sim, started, "sending", "", job.batch)
        History.put(this, e0)
        try { Sender.send(this, job.to, job.text, sub) } catch (e: Exception) {
            last("job ${job.id} could not be sent: ${e.javaClass.simpleName}")
            History.update(this, job.id) { it.copy(state = "failed", reply = "Could not send: " + e.javaClass.simpleName) }
            report(api, job.id, false, "Could not send: " + e.javaClass.simpleName); return
        }
        // Reported as sent at once, so the PC and the next job are not held up; the device's answer is added later by checkPending.
        report(api, job.id, true, "")
        History.update(this, job.id) { it.copy(state = "sent") }
        pending.add(Pending(job.id, job.to, started))
        last("job ${job.id} SMS sent from $sim, waiting for the device's answer")
    }

    private class Pending(val id: Long, val to: String, val started: Long)
    private val pending = java.util.concurrent.CopyOnWriteArrayList<Pending>()

    private fun checkPending(api: Api) {
        for (p in pending) {
            val reply = Replies.since(p.to, p.started)
            if (reply != null) { pending.remove(p); report(api, p.id, true, reply); History.update(this, p.id) { it.copy(state = "replied", reply = Rules.mask(reply)) }; last("job ${p.id}: the device answered") }
            else if (System.currentTimeMillis() - p.started > 600000) { pending.remove(p); History.update(this, p.id) { it.copy(state = "noreply") }; last("job ${p.id}: no answer from the device in 10 minutes") }
        }
    }

    private fun simName(sub: Int): String = if (sub < 0) "the phone's default SIM" else try {
        "SIM " + ((getSystemService(android.telephony.SubscriptionManager::class.java).getActiveSubscriptionInfo(sub)?.simSlotIndex ?: -1) + 1)
    } catch (e: SecurityException) { "the chosen SIM" }

    /** The relay drops about 1 request in 20 (504), so a result is tried up to 5 times before it is given up and logged. */
    private fun report(api: Api, id: Long, ok: Boolean, reply: String) {
        for (i in 1..5) { try { api.result(id, ok, reply); return } catch (e: Exception) { if (i == 5) EventLog.add(this, "job $id: result NOT delivered to the server (" + (e.message ?: e.javaClass.simpleName) + ")") else Thread.sleep(3000) } }
    }

    /** What happened to the latest job, with the time. Never the command text or the number. */
    private fun last(text: String) { EventLog.add(this, text); getSharedPreferences("apmia", MODE_PRIVATE).edit().putString("last", java.text.DateFormat.getTimeInstance().format(java.util.Date()) + " " + text).apply() }

    private fun status(text: String) {
        getSharedPreferences("apmia", MODE_PRIVATE).edit().putString("status", text).apply()
        getSystemService(NotificationManager::class.java).notify(1, Notification.Builder(this, "apmia").setContentTitle("APM IA Phone is running").setContentText(text).setSmallIcon(android.R.drawable.stat_notify_sync).setOnlyAlertOnce(true).build())
    }

    override fun onDestroy() { EventLog.add(this, "Service stopped"); stop = true; wake?.let { if (it.isHeld) it.release() }; Store(this).running = false; super.onDestroy() }
}
