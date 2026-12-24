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
    @Test fun emptyAndTooLongAreRefused() { assertFalse(Rules.commandOk("")); assertFalse(Rules.commandOk("A".repeat(161))) }
    @Test fun numbersMustBePlain() { assertTrue(Rules.numberOk("+911000000001")); assertTrue(Rules.numberOk("1000000001")); assertFalse(Rules.numberOk("x/../y")); assertFalse(Rules.numberOk("12")) }
    @Test fun repliesMatchOnLastDigits() { assertTrue(Rules.sameNumber("+911000000001", "01000000001")); assertFalse(Rules.sameNumber("+911000000001", "+912000000002")) }
}
