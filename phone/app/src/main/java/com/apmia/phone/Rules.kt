package com.apmia.phone

/** The phone checks what the server hands it once more before anything leaves the SIM: the same plain rules as the server, nothing fancy. */
object Rules {
    private val dangerous = listOf("MRESET", "VRESET", "SETDEFAULT", "SETDFTP", "SETMRESET")
    private val number = Regex("^\\+?\\d{8,15}$")

    private val spaced = listOf("SET FOTA ", "SET MOTA ")

    /** One word with no spaces or control characters (only the fixed "SET FOTA " / "SET MOTA " start has a space), at most 160 characters, never a reset-type command. */
    fun commandOk(text: String): Boolean {
        val body = spaced.firstOrNull { text.startsWith(it) }?.let { text.substring(it.length) } ?: text
        return body.isNotEmpty() && text.length <= 160 && body.none { it.isWhitespace() || it.isISOControl() } &&
            dangerous.none { text.uppercase().replace(" ", "").contains(it) }
    }

    fun numberOk(n: String): Boolean = number.matches(n)

    /** A reply counts when it comes from the device's number (compared on the last 9 digits, so +91 and 0 prefixes do not matter). */
    fun sameNumber(a: String, b: String): Boolean {
        val x = a.filter { it.isDigit() }.takeLast(9); val y = b.filter { it.isDigit() }.takeLast(9)
        return x.length == 9 && x == y
    }
}
