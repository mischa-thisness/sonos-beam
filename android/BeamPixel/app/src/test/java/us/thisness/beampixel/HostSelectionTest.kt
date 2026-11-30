package us.thisness.beampixel

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test

class HostSelectionTest {

    @Test
    fun prefersPrimaryHostWithSpdifOverSecondary() {
        val mac = HostProbeResult("studio-mac", "192.0.2.10", false, "host", true, "Beam", 6)
        val win = HostProbeResult("desk-pc", "192.0.2.20", false, "client", false, "VB-Cable", 4)
        val picked = HostSelector.selectBestHost(listOf(win, mac), preferredHost = "auto")
        assertEquals("studio-mac", picked?.hostName)
        assertEquals("192.0.2.10", picked?.ip)
    }

    @Test
    fun prefersCurrentlyStreamingHostFirst() {
        val mac = HostProbeResult("studio-mac", "192.0.2.10", false, "host", true, "Beam", 5, pixelStreaming = false)
        val win = HostProbeResult("desk-pc", "192.0.2.20", false, "client", false, "Headphones", 8, pixelStreaming = true)
        val picked = HostSelector.selectBestHost(listOf(mac, win), preferredHost = "auto")
        assertEquals("desk-pc", picked?.hostName)
    }

    @Test
    fun prefersLanOverTailscaleForSameHost() {
        val macTs = HostProbeResult("studio-mac", "100.64.0.10", true, "host", true, "Beam", 12)
        val macLan = HostProbeResult("studio-mac", "192.0.2.10", false, "host", true, "Beam", 15)
        val picked = HostSelector.selectBestHost(listOf(macTs, macLan), preferredHost = "auto")
        assertEquals("192.0.2.10", picked?.ip)
    }

    @Test
    fun respectsExplicitPreferredHost() {
        val mac = HostProbeResult("studio-mac", "192.0.2.10", false, "host", true, "Beam", 5)
        val win = HostProbeResult("desk-pc", "192.0.2.20", false, "idle", false, "Speakers", 6)
        val picked = HostSelector.selectBestHost(listOf(mac, win), preferredHost = "desk-pc")
        assertEquals("desk-pc", picked?.hostName)
    }

    @Test
    fun returnsNullOnEmptyList() {
        assertNull(HostSelector.selectBestHost(emptyList()))
    }
}
