package com.apmia.phone

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class RulesTest {
    @Test fun ftpPasswordIsMasked() {
        assertEquals("SET FOTA 10.1.1.1,21,ftpuser,****,QT.bin", Rules.mask("SET FOTA 10.1.1.1,21,ftpuser,ftppass9,QT.bin"))
        assertEquals("set mota 10.1.1.1,21,u,****,Q.bin", Rules.mask("set mota 10.1.1.1,21,u,secret,Q.bin"))
        assertEquals("GETSTATUS", Rules.mask("GETSTATUS"))
        assertEquals("SET SLEEP 30,90", Rules.mask("SET SLEEP 30,90"))
    }
    @Test fun lastFourOnly() { assertEquals("…1234", Rules.last4("+911000001234")); assertEquals("…", Rules.last4("")) }
    @Test fun pairLinkIsRead() {
        val pin = "A".repeat(64); val l = parsePairLink("apmia://pair?a=https%3A%2F%2F78.46.190.117%3A50201&p=$pin&c=ABCD2345")!!
        assertTrue(l.address == "https://78.46.190.117:50201" && l.pin == pin && l.code == "ABCD2345")
    }
    @Test fun badPairLinksAreRefused() {
        val pin = "A".repeat(64)
        for (t in listOf("hello", "apmia://pair?a=http%3A%2F%2Fx&p=$pin&c=C", "apmia://pair?a=https%3A%2F%2Fx&p=short&c=C", "apmia://pair?a=https%3A%2F%2Fx&p=$pin", "https://evil/pair?a=https%3A%2F%2Fx&p=$pin&c=C")) assertTrue(t, parsePairLink(t) == null)
    }
    @Test fun plainCommandIsOk() = assertTrue(Rules.commandOk("GETSTATUSX"))
    @Test fun spacesAreAllowed() { assertTrue(Rules.commandOk("GET STATUS")); assertTrue(Rules.commandOk("SET SLEEP 30,90")) }
    @Test fun tabsAndEdgesAreRefused() { assertFalse(Rules.commandOk("GET\tSTATUS")); assertFalse(Rules.commandOk(" GETX")); assertFalse(Rules.commandOk("GETX ")); assertFalse(Rules.commandOk("SET DEF AULT")) }
    @Test fun firmwareStartMayHaveOneSpace() { assertTrue(Rules.commandOk("SET FOTA 1.1.1.1,21,u,p,f.bin")); assertTrue(Rules.commandOk("SET MOTA 1.1.1.1,21,u,p,f.bin")) }
    @Test fun resetsWithSpacesAreRefused() { assertFalse(Rules.commandOk("SET DEFAULT")); assertFalse(Rules.commandOk("M RESET")) }
    @Test fun resetsAreRefused() { for (c in listOf("MRESET", "setmreset", "VRESET1", "SETDEFAULT", "SETDFTP")) assertFalse(c, Rules.commandOk(c)) }
    @Test fun onlyTheExactRestartIsAllowed() { assertTrue(Rules.commandOk("SETVRESET")); for (c in listOf("SET VRESET", "SETVRESET1", "VRESET")) assertFalse(c, Rules.commandOk(c)) }
    @Test fun emptyAndTooLongAreRefused() { assertFalse(Rules.commandOk("")); assertFalse(Rules.commandOk("A".repeat(161))) }
    @Test fun numbersMustBePlain() { assertTrue(Rules.numberOk("+911000000001")); assertTrue(Rules.numberOk("1000000001")); assertFalse(Rules.numberOk("x/../y")); assertFalse(Rules.numberOk("12")) }
    @Test fun repliesMatchOnLastDigits() { assertTrue(Rules.sameNumber("+911000000001", "01000000001")); assertFalse(Rules.sameNumber("+911000000001", "+912000000002")) }
    private fun e(id: Long, imei: String, reply: String = "") = Entry(id, imei, "", "", "", "", "", id, "sent", reply, "")
    @Test fun activityIsGroupedByDeviceNewestFirst() {
        val g = byDevice(listOf(e(4, "860000000000002"), e(3, "860000000000001", "OK"), e(2, "860000000000002", "A"), e(1, "860000000000001")), "")
        assertEquals(listOf("860000000000002", "860000000000001"), g.map { it.first })
        assertEquals(listOf(4L, 2L), g[0].second.map { it.id })
    }
    @Test fun activitySearchMatchesAnyPartOfTheImei() {
        val all = listOf(e(2, "860000000000002"), e(1, "860000000000001"))
        assertEquals(listOf("860000000000001"), byDevice(all, " 0001 ").map { it.first })
        assertEquals(2, byDevice(all, "").size)
        assertTrue(byDevice(all, "999").isEmpty())
    }
    @Test fun firmwareFileIsReadFromTheCommand() {
        assertEquals("QT.bin", Rules.firmwareFile("SET FOTA 10.1.1.1,21,u,****,QT.bin"))
        assertEquals("G.bin", Rules.firmwareFile("set mota 10.1.1.1,21,u,****,G.bin"))
        assertEquals("", Rules.firmwareFile("GETVSTATUS"))
    }
    @Test fun everyReplyIsKeptInOrder() {
        Replies.put("+919000000001", "FOTA START", 1000)
        Replies.put("+919000000001", "DOWNLOADING", 1000) // same millisecond
        val two = Replies.since("9000000001", 500)
        assertEquals(listOf("FOTA START", "DOWNLOADING"), two.map { it.text })
        Replies.put("+919000000001", "UPDATE OK", 2000)
        assertEquals(listOf("UPDATE OK"), Replies.since("9000000001", 500, two.last().seq).map { it.text })
        assertTrue(Replies.since("9000000001", 3000).isEmpty())
    }
}
