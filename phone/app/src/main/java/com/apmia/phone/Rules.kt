package com.apmia.phone

/** The phone checks what the server hands it once more before anything leaves the SIM: the same plain rules as the server, nothing fancy. */
/** What the PC's pairing QR code holds: apmia://pair?a=<https relay address>&p=<certificate SHA-256, 64 hex>&c=<one-time code>. */
data class PairLink(val address: String, val pin: String, val code: String)

fun parsePairLink(text: String): PairLink? {
    val t = text.trim(); if (!t.startsWith("apmia://pair?")) return null
    val q = t.substringAfter('?').split('&').mapNotNull { p -> p.split('=', limit = 2).takeIf { it.size == 2 }?.let { it[0] to java.net.URLDecoder.decode(it[1], "UTF-8") } }.toMap()
    val a = q["a"] ?: return null; val p = q["p"] ?: return null; val c = q["c"] ?: return null
    return if (a.startsWith("https://") && Regex("^[0-9A-Fa-f]{64}$").matches(p) && c.isNotBlank()) PairLink(a, p, c) else null
}

object Rules {
    private val dangerous = listOf("MRESET", "VRESET", "SETDEFAULT", "SETDFTP", "SETMRESET")
    private val number = Regex("^\\+?\\d{8,15}$")

    /** Ordinary spaces are fine; no tabs, line breaks or control characters, not starting or ending with a space, at most 160 characters, never a reset-type command except SETVRESET, which only restarts. */
    fun commandOk(text: String): Boolean {
        return text.isNotEmpty() && text.length <= 160 && !text.startsWith(" ") && !text.endsWith(" ") && text.none { (it.isWhitespace() && it != ' ') || it.isISOControl() } &&
            (text.equals("SETVRESET", ignoreCase = true) || dangerous.none { text.uppercase().replace(" ", "").contains(it) })
    }

    fun firmwareFile(command: String): String {
        val u = command.uppercase()
        return if ((u.startsWith("SET FOTA ") || u.startsWith("SET MOTA ")) && ',' in command) command.substringAfterLast(',') else ""
    }

    /** What the screen shows of a command: the FTP password of a firmware command (4th value) is never displayed. */
    fun mask(text: String): String {
        val u = text.uppercase()
        if (!(u.startsWith("SET FOTA ") || u.startsWith("SET MOTA "))) return text
        val head = text.substring(0, 9); val parts = text.substring(9).split(",").toMutableList()
        if (parts.size > 3) parts[3] = "****"
        return head + parts.joinToString(",")
    }

    fun last4(n: String): String = "…" + n.filter { it.isDigit() }.takeLast(4)

    fun numberOk(n: String): Boolean = number.matches(n)

    /** A reply counts when it comes from the device's number (compared on the last 9 digits, so +91 and 0 prefixes do not matter). */
    fun sameNumber(a: String, b: String): Boolean {
        val x = a.filter { it.isDigit() }.takeLast(9); val y = b.filter { it.isDigit() }.takeLast(9)
        return x.length == 9 && x == y
    }
}
