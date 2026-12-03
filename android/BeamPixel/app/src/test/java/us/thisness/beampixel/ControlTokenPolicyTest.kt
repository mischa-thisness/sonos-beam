package us.thisness.beampixel

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class ControlTokenPolicyTest {

    @Test
    fun recognisesTailscaleRange() {
        assertTrue(ControlTokenPolicy.isTailscaleIp("100.64.0.10"))
        assertTrue(ControlTokenPolicy.isTailscaleIp("100.127.255.254"))
        assertTrue(ControlTokenPolicy.isTailscaleIp("fd7a:115c:a1e0::1"))
        assertFalse(ControlTokenPolicy.isTailscaleIp("100.63.0.1"))
        assertFalse(ControlTokenPolicy.isTailscaleIp("100.128.0.1"))
        assertFalse(ControlTokenPolicy.isTailscaleIp("192.0.2.10"))
        assertFalse(ControlTokenPolicy.isTailscaleIp("not-an-ip"))
    }

    @Test
    fun tokenGoesOnlyToTailscaleByDefault() {
        assertEquals("test-pixel-token", ControlTokenPolicy.tokenFor("100.64.0.10", "test-pixel-token", allowLan = false))
        assertEquals("", ControlTokenPolicy.tokenFor("192.0.2.10", "test-pixel-token", allowLan = false))
    }

    @Test
    fun lanOptInSendsTokenToLanHosts() {
        assertEquals("test-pixel-token", ControlTokenPolicy.tokenFor("192.0.2.10", "test-pixel-token", allowLan = true))
        assertEquals("", ControlTokenPolicy.tokenFor("192.0.2.10", "", allowLan = true))
    }
}
