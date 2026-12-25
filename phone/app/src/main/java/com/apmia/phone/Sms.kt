package com.apmia.phone

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.os.Build
import android.provider.Telephony
import android.telephony.SmsManager
import java.util.concurrent.ConcurrentHashMap

/** Remembers the last SMS from each number so the service can pick up the device's answer to what it just sent. Kept in memory only, never written down. */
object Replies {
    private val last = ConcurrentHashMap<String, Pair<Long, String>>()
    fun put(from: String, text: String) { last[from] = System.currentTimeMillis() to text }
    fun since(number: String, startedAt: Long): String? =
        last.entries.firstOrNull { Rules.sameNumber(it.key, number) && it.value.first >= startedAt }?.value?.second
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
