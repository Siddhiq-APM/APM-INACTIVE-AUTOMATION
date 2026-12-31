package com.apmia.phone

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.os.Build
import android.provider.Telephony
import android.telephony.SmsManager
import java.util.concurrent.ConcurrentHashMap

/** One SMS received, numbered in the order of arrival. */
data class Sms(val seq: Long, val at: Long, val text: String)

/** Remembers the SMS of the last 30 minutes from each number so the service can pick up everything the device answers (a firmware update answers in several). Kept in memory only, never written down. */
object Replies {
    const val KEEP = 30 * 60000L
    private val got = ConcurrentHashMap<String, List<Sms>>()
    private val count = java.util.concurrent.atomic.AtomicLong()
    fun put(from: String, text: String, at: Long = System.currentTimeMillis()) {
        got.compute(from) { _, l -> (l.orEmpty().filter { at - it.at < KEEP } + Sms(count.incrementAndGet(), at, text)).takeLast(20) }
    }
    /** What this number sent from startedAt on and is newer than the message numbered after, oldest first. */
    fun since(number: String, startedAt: Long, after: Long = 0): List<Sms> =
        got.entries.filter { Rules.sameNumber(it.key, number) }.flatMap { it.value }.filter { it.at >= startedAt && it.seq > after }.sortedBy { it.seq }
}

class SmsReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (intent.action != Telephony.Sms.Intents.SMS_RECEIVED_ACTION) return
        val parts = Telephony.Sms.Intents.getMessagesFromIntent(intent)
        val from = parts.firstOrNull()?.originatingAddress ?: return
        Replies.put(from, parts.joinToString("") { it.messageBody ?: "" })
    }
}

class BootReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        if (Store(context).running && Store(context).paired) context.startForegroundService(Intent(context, PollService::class.java))
    }
}

object Sender {
    /** Sends from the chosen SIM (subId >= 0) or, with -1, from the phone's default SIM for SMS. */
    fun send(context: Context, to: String, text: String, subId: Int = -1) {
        val base = if (Build.VERSION.SDK_INT >= 31) context.getSystemService(SmsManager::class.java) else @Suppress("DEPRECATION") SmsManager.getDefault()
        val sms = when {
            subId < 0 -> base
            Build.VERSION.SDK_INT >= 31 -> base.createForSubscriptionId(subId)
            else -> @Suppress("DEPRECATION") SmsManager.getSmsManagerForSubscriptionId(subId)
        }
        sms.sendTextMessage(to, null, text, null, null)
    }
}
