package com.apmia.phone

import android.content.Context
import org.json.JSONArray
import org.json.JSONObject

/** One SMS job as the phone saw it. The command is kept already masked (FTP password as ****) and the device number only as its last 4 digits. */
data class Entry(val id: Long, val imei: String, val label: String, val who: String, val command: String, val to4: String, val sim: String, val at: Long, val state: String, val reply: String, val batch: String) {
    /** sending, sent (no answer yet), replied, noreply, failed */
    fun toJson() = JSONObject().put("id", id).put("imei", imei).put("label", label).put("who", who).put("cmd", command).put("to4", to4).put("sim", sim).put("at", at).put("state", state).put("reply", reply).put("batch", batch)
    companion object {
        fun from(j: JSONObject) = Entry(j.getLong("id"), j.optString("imei"), j.optString("label"), j.optString("who"), j.optString("cmd"), j.optString("to4"), j.optString("sim"), j.optLong("at"), j.optString("state"), j.optString("reply"), j.optString("batch"))
    }
}

/** The last 1000 jobs, kept on the phone. Cleared with the Clear button; never sent anywhere. */
object History {
    private const val MAX = 1000
    @Synchronized fun all(c: Context): List<Entry> {
        val s = c.getSharedPreferences("apmia", Context.MODE_PRIVATE).getString("history", "[]") ?: "[]"
        return try { val a = JSONArray(s); (0 until a.length()).map { Entry.from(a.getJSONObject(it)) } } catch (e: Exception) { emptyList() }
    }
    @Synchronized private fun save(c: Context, l: List<Entry>) {
        c.getSharedPreferences("apmia", Context.MODE_PRIVATE).edit().putString("history", JSONArray(l.take(MAX).map { it.toJson() }).toString()).apply()
    }
    @Synchronized fun put(c: Context, e: Entry) { save(c, listOf(e) + all(c).filter { it.id != e.id }) }
    @Synchronized fun update(c: Context, id: Long, f: (Entry) -> Entry) { save(c, all(c).map { if (it.id == id) f(it) else it }) }
    @Synchronized fun clear(c: Context) { save(c, emptyList()) }
}

/** Jobs per device for the Activity tab: the device used most recently first, its jobs newest first. The search matches any part of the IMEI. */
fun byDevice(all: List<Entry>, search: String): List<Pair<String, List<Entry>>> {
    val q = search.trim()
    return all.filter { q.isEmpty() || it.imei.contains(q) }.groupBy { it.imei }.toList()
}
