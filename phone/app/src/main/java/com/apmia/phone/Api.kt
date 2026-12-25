package com.apmia.phone

import android.content.Context
import org.json.JSONObject
import java.net.URL
import java.security.MessageDigest
import java.security.SecureRandom
import java.security.cert.X509Certificate
import javax.net.ssl.HttpsURLConnection
import javax.net.ssl.SSLContext
import javax.net.ssl.X509TrustManager

class Job(val id: Long, val to: String, val text: String, val imei: String = "", val label: String = "", val who: String = "", val batch: String = "")

class Notice(val id: Long, val text: String)
class Polled(val job: Job?, val notices: List<Notice>)

/** Saved pairing: the relay address, its pinned certificate fingerprint (SHA-256, as on the PC's Remote viewer page) and the token the server gave this phone. */
class Store(ctx: Context) {
    private val p = ctx.getSharedPreferences("apmia", Context.MODE_PRIVATE)
    var address: String get() = p.getString("address", BuildConfig.RELAY_ADDRESS) ?: ""; set(v) = p.edit().putString("address", v).apply()
    var pin: String get() = p.getString("pin", BuildConfig.RELAY_PIN) ?: ""; set(v) = p.edit().putString("pin", v).apply()
    /** The SIM to send from (a subscription id), or -1 for the phone's own default SIM for SMS. */
    var simSub: Int get() = p.getInt("simSub", -1); set(v) = p.edit().putInt("simSub", v).apply()
    var token: String get() = p.getString("token", "") ?: ""; set(v) = p.edit().putString("token", v).apply()
    var running: Boolean get() = p.getBoolean("running", false); set(v) = p.edit().putBoolean("running", v).apply()
    val paired get() = token.isNotEmpty() && address.isNotEmpty()
}

/** The three phone routes. The token travels as the apm_session cookie because that is the one cookie the relay carries; the server checks it itself. */
class Api(private val address: String, private val pin: String, private val token: String = "") {
    class Failed(msg: String) : Exception(msg)

    /** One socket factory for the life of this Api: the connection (and its TLS handshake) is then reused between the 15-second polls instead of redone each time. */
    private val factory by lazy {
        // Only the certificate whose SHA-256 matches the pinned fingerprint is trusted (the relay's certificate is self-signed).
        val tm = object : X509TrustManager {
            override fun checkClientTrusted(chain: Array<X509Certificate>, authType: String) {}
            override fun checkServerTrusted(chain: Array<X509Certificate>, authType: String) {
                val sum = MessageDigest.getInstance("SHA-256").digest(chain[0].encoded).joinToString("") { "%02x".format(it) }
                if (sum != pin.replace(":", "").replace(" ", "").lowercase()) throw java.security.cert.CertificateException("Certificate does not match the pinned fingerprint.")
            }
            override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
        }
        val ctx = SSLContext.getInstance("TLS"); ctx.init(null, arrayOf(tm), SecureRandom())
        ctx.socketFactory
    }

    private fun call(method: String, path: String, body: JSONObject?): JSONObject {
        val c = URL(address.trimEnd('/') + path).openConnection() as HttpsURLConnection
        c.sslSocketFactory = factory; c.hostnameVerifier = javax.net.ssl.HostnameVerifier { _, _ -> true } // the pin, not the name, identifies the relay
        c.requestMethod = method; c.connectTimeout = 15000; c.readTimeout = 20000
        c.setRequestProperty("X-APM-Request", "local")
        if (token.isNotEmpty()) c.setRequestProperty("Cookie", "apm_session=$token")
        if (body != null) { c.doOutput = true; c.setRequestProperty("Content-Type", "application/json"); c.outputStream.use { it.write(body.toString().toByteArray()) } }
        val code = c.responseCode
        val text = (if (code in 200..299) c.inputStream else c.errorStream)?.bufferedReader()?.use { it.readText() } ?: "{}"
        val json = try { JSONObject(text) } catch (e: Exception) { JSONObject() }
        if (code !in 200..299) throw Failed(json.optString("error", "HTTP $code"))
        return json
    }

    fun pair(code: String, name: String): String = call("POST", "/api/followup/phone/pair", JSONObject().put("code", code).put("name", name)).getString("token")

    fun next(): Polled {
        val o = call("GET", "/api/followup/phone/next", null)
        val n = o.optJSONArray("notices")
        val notices = (0 until (n?.length() ?: 0)).map { n!!.getJSONObject(it).let { x -> Notice(x.getLong("id"), x.getString("text")) } }
        val j = o.optJSONObject("job") ?: return Polled(null, notices)
        return Polled(Job(j.getLong("id"), j.getString("to"), j.getString("text"), j.optString("imei"), j.optString("label"), j.optString("who"), if (j.isNull("batch")) "" else j.optString("batch")), notices)
    }

    fun result(id: Long, ok: Boolean, reply: String) { call("POST", "/api/followup/phone/$id/result", JSONObject().put("ok", ok).put("reply", reply)) }
}
