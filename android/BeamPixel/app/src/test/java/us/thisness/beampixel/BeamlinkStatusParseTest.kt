package us.thisness.beampixel

import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File

/**
 * Parses the committed `GET /beamlink` samples (tests/fixtures/beamlink-status.*.json, checked against
 * docs/schemas/beamlink-status.schema.json by tests/test_status_contract.py) through the same function
 * host discovery uses, then ranks them.
 */
class BeamlinkStatusParseTest {

    private fun fixture(name: String): JSONObject {
        var dir: File? = File(System.getProperty("user.dir") ?: ".").absoluteFile
        while (dir != null) {
            val f = File(dir, "tests/fixtures/$name")
            if (f.isFile) return JSONObject(f.readText())
            dir = dir.parentFile
        }
        throw AssertionError("tests/fixtures/$name not found above ${System.getProperty("user.dir")}")
    }

    @Test
    fun windowsSampleReportsItsAdapter() {
        val st = BeamHostClient.parseBeamlinkStatus(fixture("beamlink-status.windows.json"), fallbackName = "windows")
        assertEquals("desk-pc", st.localPeer)
        assertEquals("idle", st.activeRole)
        assertTrue(st.localHasSpdif)
        assertEquals("Beam", st.outputShort)
    }

    @Test
    fun macSampleWithoutAdapter() {
        val st = BeamHostClient.parseBeamlinkStatus(fixture("beamlink-status.macos.json"), fallbackName = "mac")
        assertEquals("studio-mac", st.localPeer)
        assertEquals("host", st.activeRole)
        assertFalse(st.localHasSpdif)
    }

    @Test
    fun olderDesktopWithoutLocalHasSpdifFallsBackToOutputIsSpdif() {
        val legacy = fixture("beamlink-status.windows.json").apply { remove("local_has_spdif") }
        assertTrue(BeamHostClient.parseBeamlinkStatus(legacy, "windows").localHasSpdif)
        legacy.put("output_is_spdif", false)
        assertFalse(BeamHostClient.parseBeamlinkStatus(legacy, "windows").localHasSpdif)
    }

    @Test
    fun blankLocalPeerUsesTheSettingsSlot() {
        val st = BeamHostClient.parseBeamlinkStatus(JSONObject().put("local_peer", ""), fallbackName = "mac")
        assertEquals("mac", st.localPeer)
        assertEquals("idle", st.activeRole)
        assertFalse(st.localHasSpdif)
    }

    @Test
    fun idleHostsRankTheAdapterOwnerFirst() {
        val win = BeamHostClient.parseBeamlinkStatus(fixture("beamlink-status.windows.json"), "windows")
        val mac = BeamHostClient.parseBeamlinkStatus(fixture("beamlink-status.macos.json"), "mac")
        // Both idle; the Mac answers faster but has no adapter.
        val winProbe = HostProbeResult(win.localPeer, "192.0.2.20", false, "idle", win.localHasSpdif, win.outputShort, 9, platform = "windows")
        val macProbe = HostProbeResult(mac.localPeer, "192.0.2.10", false, "idle", mac.localHasSpdif, mac.outputShort, 2, platform = "mac")
        assertEquals("desk-pc", HostSelector.selectBestHost(listOf(macProbe, winProbe))?.hostName)
    }
}
