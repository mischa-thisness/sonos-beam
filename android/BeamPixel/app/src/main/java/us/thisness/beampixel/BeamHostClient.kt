package us.thisness.beampixel

import android.content.Context
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.withContext
import org.json.JSONObject
import java.net.HttpURLConnection
import java.net.URL

data class PixelHostStatus(
    val ok: Boolean,
    val state: String,
    val streaming: Boolean,
    val connecting: Boolean,
    val directUdpActive: Boolean,
    val transport: String,
    val outputRoute: String,
    val gain: Double,
    val muted: Boolean,
    val duplicateOnPixel: Boolean,
    val targetBufferMs: Int,
    val statusDetail: String,
    val error: String = ""
)

/**
 * Where the X-Beam-Token may go. The desktop control API is plain HTTP, so on the LAN any on-path
 * observer could read the token: it is sent only to Tailscale addresses (100.64.0.0/10, carried inside
 * the WireGuard tunnel) unless the user turns on "Also send the token to LAN hosts". The desktop apps
 * apply the same rule (allow_lan_tokens).
 */
object ControlTokenPolicy {
    fun isTailscaleIp(ip: String): Boolean {
        val host = ip.trim().removePrefix("[").removeSuffix("]").lowercase()
        if (host.startsWith("fd7a:115c:a1e0:")) return true
        val parts = host.split(".")
        if (parts.size != 4) return false
        val a = parts[0].toIntOrNull() ?: return false
        val b = parts[1].toIntOrNull() ?: return false
        return a == 100 && b in 64..127
    }

    /** The token to send to [ip], or "" when it must not leave the phone for that address. */
    fun tokenFor(ip: String, token: String, allowLan: Boolean): String =
        if (token.isNotEmpty() && (allowLan || isTailscaleIp(ip))) token else ""
}

object BeamHostClient {
    private const val CONTROL_PORT = 18420

    /** [platform] is the Settings slot the address came from: "mac" or "windows". */
    private data class EndpointDef(val platform: String, val ip: String, val isTailscale: Boolean)

    private fun configuredEndpoints(ctx: Context): List<EndpointDef> = listOf(
        EndpointDef("mac", BeamPrefs.getMacLanIp(ctx), false),
        EndpointDef("windows", BeamPrefs.getWinLanIp(ctx), false),
        EndpointDef("mac", BeamPrefs.getMacTsIp(ctx), true),
        EndpointDef("windows", BeamPrefs.getWinTsIp(ctx), true)
    ).filter { it.ip.isNotBlank() }.distinctBy { it.ip }

    suspend fun discoverBestHost(ctx: Context): HostProbeResult? = coroutineScope {
        val probes = configuredEndpoints(ctx).map { ep ->
            val token = BeamPrefs.controlTokenFor(ctx, ep.ip)
            async(Dispatchers.IO) { probeEndpoint(ep, token) }
        }.awaitAll().filterNotNull()
        HostSelector.selectBestHost(probes, BeamPrefs.getPreferredHost(ctx))
    }

    private fun probeEndpoint(ep: EndpointDef, token: String): HostProbeResult? {
        val timeoutMs = if (ep.isTailscale) 1300 else 850
        val t0 = System.nanoTime()
        val blResp = httpJson("GET", ep.ip, "/beamlink", token, timeoutMs) ?: return null
        val rttMs = ((System.nanoTime() - t0) / 1_000_000L).coerceAtLeast(1L)

        val bl = parseBeamlinkStatus(blResp, fallbackName = ep.platform)

        val pxResp = httpJson("GET", ep.ip, "/pixel-audio", token, timeoutMs)
        val outputShort = bl.outputShort
        return HostProbeResult(
            hostName = bl.localPeer,
            ip = ep.ip,
            isTailscale = ep.isTailscale,
            activeRole = bl.activeRole,
            localHasSpdif = bl.localHasSpdif,
            outputShort = outputShort,
            rttMs = rttMs,
            pixelStreaming = pxResp?.optBoolean("streaming", false) ?: false,
            pixelConnecting = pxResp?.optBoolean("connecting", false) ?: false,
            pixelTransport = pxResp?.optString("transport", "Standby") ?: "Standby",
            pixelOutputRoute = pxResp?.optString("output_route", "→ $outputShort") ?: "→ $outputShort",
            pixelGain = pxResp?.optDouble("gain", 1.0) ?: 1.0,
            pixelMuted = pxResp?.optBoolean("muted", false) ?: false,
            pixelDup = pxResp?.optBoolean("duplicate_on_pixel", false) ?: false,
            pixelBufferMs = pxResp?.optInt("target_buffer_ms", 50) ?: 50,
            pixelStatus = pxResp?.optString("status", "Standby") ?: "Standby",
            platform = ep.platform
        )
    }

    /** The fields of `GET /beamlink` that host selection uses (docs/schemas/beamlink-status.schema.json). */
    data class BeamlinkStatus(
        val localPeer: String,
        val activeRole: String,
        val localHasSpdif: Boolean,
        val outputShort: String
    )

    /**
     * Reads `GET /beamlink` from either desktop. `local_has_spdif` says the S/PDIF adapter is plugged
     * into that computer; desktops older than the schema do not send it, so `output_is_spdif` (the
     * computer is playing to the adapter right now) stands in for it.
     */
    internal fun parseBeamlinkStatus(obj: JSONObject, fallbackName: String): BeamlinkStatus = BeamlinkStatus(
        localPeer = obj.optString("local_peer", fallbackName).ifBlank { fallbackName },
        activeRole = obj.optString("active_role", "idle"),
        localHasSpdif = if (obj.has("local_has_spdif")) obj.optBoolean("local_has_spdif", false)
            else obj.optBoolean("output_is_spdif", false),
        outputShort = obj.optString("output_short", "Beam")
    )

    suspend fun getPixelStatus(ip: String, token: String): PixelHostStatus? = withContext(Dispatchers.IO) {
        val obj = httpJson("GET", ip, "/pixel-audio", token, 2000) ?: return@withContext null
        parsePixelStatus(obj)
    }

    suspend fun startStream(ip: String, token: String, forceBeam: Boolean): PixelHostStatus? = withContext(Dispatchers.IO) {
        val route = if (forceBeam) "/pixel-audio/beam" else "/pixel-audio/start"
        val initial = httpJson("POST", ip, route, token, 3000) ?: return@withContext null
        var status = parsePixelStatus(initial)
        // Wait briefly for ADB / scrcpy handshake to settle so Tile & Widgets reflect live streaming state
        if (status.connecting && !status.streaming) {
            repeat(12) {
                delay(350)
                val polled = httpJson("GET", ip, "/pixel-audio", token, 1500) ?: return@repeat
                status = parsePixelStatus(polled)
                if (status.streaming || status.state == "error" || status.state == "idle") {
                    return@withContext status
                }
            }
        }
        status
    }

    suspend fun stopStream(ip: String, token: String): PixelHostStatus? = withContext(Dispatchers.IO) {
        val obj = httpJson("POST", ip, "/pixel-audio/stop", token, 2500) ?: return@withContext null
        parsePixelStatus(obj)
    }

    suspend fun setGain(ip: String, token: String, gain: Double): PixelHostStatus? = withContext(Dispatchers.IO) {
        val clamped = String.format(java.util.Locale.US, "%.2f", gain.coerceIn(0.0, 1.5))
        val obj = httpJson("POST", ip, "/pixel-audio/gain/$clamped", token, 2000) ?: return@withContext null
        parsePixelStatus(obj)
    }

    suspend fun setMuted(ip: String, token: String, muted: Boolean): PixelHostStatus? = withContext(Dispatchers.IO) {
        val arg = if (muted) "on" else "off"
        val obj = httpJson("POST", ip, "/pixel-audio/mute/$arg", token, 2000) ?: return@withContext null
        parsePixelStatus(obj)
    }

    suspend fun setBufferMs(ip: String, token: String, ms: Int): PixelHostStatus? = withContext(Dispatchers.IO) {
        val valid = if (ms == 35 || ms == 50 || ms == 80) ms else 50
        val obj = httpJson("POST", ip, "/pixel-audio/buffer/$valid", token, 2000) ?: return@withContext null
        parsePixelStatus(obj)
    }

    suspend fun setDup(ip: String, token: String, dup: Boolean): PixelHostStatus? = withContext(Dispatchers.IO) {
        val arg = if (dup) "on" else "off"
        val obj = httpJson("POST", ip, "/pixel-audio/dup/$arg", token, 2500) ?: return@withContext null
        parsePixelStatus(obj)
    }

    private fun parsePixelStatus(obj: JSONObject): PixelHostStatus = PixelHostStatus(
        ok = obj.optBoolean("ok", true),
        state = obj.optString("state", "idle"),
        streaming = obj.optBoolean("streaming", false),
        connecting = obj.optBoolean("connecting", false),
        directUdpActive = obj.optBoolean("direct_udp_active", false),
        transport = obj.optString("transport", "Standby"),
        outputRoute = obj.optString("output_route", "→ Beam"),
        gain = obj.optDouble("gain", 1.0),
        muted = obj.optBoolean("muted", false),
        duplicateOnPixel = obj.optBoolean("duplicate_on_pixel", false),
        targetBufferMs = obj.optInt("target_buffer_ms", 50),
        statusDetail = obj.optString("status", "Standby"),
        error = obj.optString("error", "")
    )

    private fun httpJson(method: String, ip: String, path: String, token: String, timeoutMs: Int): JSONObject? {
        var conn: HttpURLConnection? = null
        return try {
            val url = URL("http://$ip:$CONTROL_PORT$path")
            conn = (url.openConnection() as HttpURLConnection).apply {
                requestMethod = method
                connectTimeout = timeoutMs
                readTimeout = timeoutMs
                useCaches = false
                if (token.isNotEmpty()) {
                    setRequestProperty("X-Beam-Token", token)
                }
                if (method == "POST") {
                    doOutput = true
                    setFixedLengthStreamingMode(0)
                }
            }
            val code = conn.responseCode
            val stream = if (code in 200..299) conn.inputStream else conn.errorStream
            val body = stream?.bufferedReader()?.use { it.readText() }.orEmpty()
            if (body.isBlank()) {
                if (code in 200..299) JSONObject().put("ok", true) else null
            } else {
                JSONObject(body).also { json ->
                    if (code !in 200..299 && !json.has("ok")) {
                        json.put("ok", false)
                    }
                }
            }
        } catch (_: Exception) {
            null
        } finally {
            conn?.disconnect()
        }
    }
}
