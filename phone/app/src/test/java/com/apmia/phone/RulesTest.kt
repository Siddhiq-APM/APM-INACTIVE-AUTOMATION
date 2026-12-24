package com.apmia.phone

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class RulesTest {
    @Test fun plainCommandIsOk() = assertTrue(Rules.commandOk("GETSTATUSX"))
    @Test fun spaceIsRefused() = assertFalse(Rules.commandOk("GET STATUS"))
    @Test fun firmwareStartMayHaveOneSpace() { assertTrue(Rules.commandOk("SET FOTA 1.1.1.1,21,u,p,f.bin")); assertTrue(Rules.commandOk("SET MOTA 1.1.1.1,21,u,p,f.bin")) }
    @Test fun otherSpacesInFirmwareAreRefused() { assertFalse(Rules.commandOk("SET FOTA 1.1.1.1, 21,u,p,f.bin")); assertFalse(Rules.commandOk("SET FOTA ")); assertFalse(Rules.commandOk("SET DEFAULT")) }
    @Test fun resetsAreRefused() { for (c in listOf("MRESET", "setmreset", "VRESET1", "SETDEFAULT", "SETDFTP")) assertFalse(c, Rules.commandOk(c)) }
    @Test fun emptyAndTooLongAreRefused() { assertFalse(Rules.commandOk("")); assertFalse(Rules.commandOk("A".repeat(161))) }
    @Test fun numbersMustBePlain() { assertTrue(Rules.numberOk("+911000000001")); assertTrue(Rules.numberOk("1000000001")); assertFalse(Rules.numberOk("x/../y")); assertFalse(Rules.numberOk("12")) }
    @Test fun repliesMatchOnLastDigits() { assertTrue(Rules.sameNumber("+911000000001", "01000000001")); assertFalse(Rules.sameNumber("+911000000001", "+912000000002")) }
}
