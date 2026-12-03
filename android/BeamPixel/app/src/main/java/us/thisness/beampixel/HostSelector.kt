package us.thisness.beampixel

data class HostProbeResult(
    val hostName: String,
    val ip: String,
    val isTailscale: Boolean,
    val activeRole: String,
    val localHasSpdif: Boolean,
    val outputShort: String,
    val rttMs: Long,
    val pixelStreaming: Boolean = false,
    val pixelConnecting: Boolean = false,
    val pixelTransport: String = "Standby",
    val pixelOutputRoute: String = "→ Beam",
    val pixelGain: Double = 1.0,
    val pixelMuted: Boolean = false,
    val pixelDup: Boolean = false,
    val pixelBufferMs: Int = 50,
    val pixelStatus: String = "Standby",
    /** Settings slot the probed address came from: "mac", "windows", or "" when unknown. */
    val platform: String = ""
)

object HostSelector {
    /**
     * Picks the best desktop host endpoint (Mac or Windows) to receive or bridge Android audio.
     *
     * Priority:
     * 1. Preferred host override (if configured & reachable): "mac" / "windows" match the Settings
     *    slot the address came from ([HostProbeResult.platform]); any other value matches the
     *    desktop's machine name (`local_peer`, [HostProbeResult.hostName]).
     * 2. Host currently streaming/connecting Pixel audio
     * 3. Active BeamLink Primary (`activeRole == "host"`)
     * 4. Host with physical USB SPDIF adapter connected (`localHasSpdif == true`)
     * 5. Direct LAN over Tailscale (`!isTailscale`)
     * 6. Lowest HTTP RTT
     */
    fun selectBestHost(candidates: List<HostProbeResult>, preferredHost: String = "auto"): HostProbeResult? {
        if (candidates.isEmpty()) return null
        val pref = preferredHost.trim().lowercase()
        val pool = if (pref != "auto" && pref.isNotEmpty()) {
            val matched = candidates.filter {
                it.platform.equals(pref, ignoreCase = true) || it.hostName.equals(pref, ignoreCase = true)
            }
            if (matched.isNotEmpty()) matched else candidates
        } else {
            candidates
        }

        // Deduplicate by hostName keeping fastest direct LAN endpoint per machine
        val perHost = pool.groupBy { it.hostName.lowercase() }.values.map { group ->
            group.sortedWith(
                compareBy<HostProbeResult> { it.isTailscale }
                    .thenBy { it.rttMs }
            ).first()
        }

        return perHost.sortedWith(
            compareByDescending<HostProbeResult> { it.pixelStreaming || it.pixelConnecting }
                .thenByDescending { it.activeRole == "host" }
                .thenByDescending { it.localHasSpdif }
                .thenBy { it.isTailscale }
                .thenBy { it.rttMs }
        ).firstOrNull()
    }
}
