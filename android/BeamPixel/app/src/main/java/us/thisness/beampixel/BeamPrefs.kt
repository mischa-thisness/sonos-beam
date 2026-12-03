package us.thisness.beampixel

import android.content.Context
import android.content.SharedPreferences

enum class CaptureMode(val key: String) {
    HOST_BRIDGE("host_bridge"),
    DIRECT_UDP("direct_udp");

    companion object {
        fun fromKey(raw: String?): CaptureMode =
            entries.firstOrNull { it.key.equals(raw, ignoreCase = true) } ?: HOST_BRIDGE
    }
}

data class BeamUiState(
    val streaming: Boolean = false,
    val connecting: Boolean = false,
    val directUdpLocal: Boolean = false,
    val transport: String = "Standby",
    val hostName: String = "",
    val hostIp: String = "",
    val outputRoute: String = "→ Beam",
    val pixelGain: Double = 1.0,
    val pixelMuted: Boolean = false,
    val duplicateOnPixel: Boolean = false,
    val bufferMs: Int = 50,
    val statusDetail: String = "Standby",
    val sonosOnline: Boolean = false,
    val sonosRoom: String = "Beam",
    val sonosRincon: String = "",
    val sonosVolume: Int = 14,
    val sonosMuted: Boolean = false,
    val sonosIsTv: Boolean = true,
    val sonosAudioIn: String = "Checking…",
    val sonosNight: Boolean = false,
    val sonosSpeech: Boolean = false,
    val sonosLoudness: Boolean = false,
    val sonosBass: Int = 0,
    val sonosTreble: Int = 0,
    val sonosHeight: Int = 0,
    val lastError: String = ""
) {
    val activePresetId: String
        get() = SonosPresets.matchId(sonosBass, sonosTreble, sonosHeight, sonosLoudness, sonosNight, sonosSpeech)
}

object BeamPrefs {
    private const val PREFS_NAME = "beam_pixel_prefs"

    const val DEFAULT_SONOS_IP = ""
    const val DEFAULT_MAC_LAN = ""
    const val DEFAULT_MAC_TS = ""
    const val DEFAULT_WIN_LAN = ""
    const val DEFAULT_WIN_TS = ""

    private fun prefs(ctx: Context): SharedPreferences =
        ctx.applicationContext.getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE)

    fun getSonosIp(ctx: Context): String =
        prefs(ctx).getString("sonos_ip", DEFAULT_SONOS_IP)?.trim().orEmpty()

    fun setSonosIp(ctx: Context, ip: String) {
        prefs(ctx).edit().putString("sonos_ip", ip.trim()).apply()
    }

    fun getMacLanIp(ctx: Context): String =
        prefs(ctx).getString("mac_lan_ip", DEFAULT_MAC_LAN)?.trim().orEmpty()

    fun getMacTsIp(ctx: Context): String =
        prefs(ctx).getString("mac_ts_ip", DEFAULT_MAC_TS)?.trim().orEmpty()

    fun getWinLanIp(ctx: Context): String =
        prefs(ctx).getString("win_lan_ip", DEFAULT_WIN_LAN)?.trim().orEmpty()

    fun getWinTsIp(ctx: Context): String =
        prefs(ctx).getString("win_ts_ip", DEFAULT_WIN_TS)?.trim().orEmpty()

    fun getPreferredHost(ctx: Context): String =
        prefs(ctx).getString("preferred_host", "auto")?.trim().orEmpty().ifEmpty { "auto" }

    fun getControlToken(ctx: Context): String =
        prefs(ctx).getString("control_token", "")?.trim().orEmpty()

    /** Off by default: the token then goes only to Tailscale addresses (see ControlTokenPolicy). */
    fun getTokenOverLan(ctx: Context): Boolean =
        prefs(ctx).getBoolean("token_over_lan", false)

    /** The control token to send to the desktop at [ip], or "" when it must not go there. */
    fun controlTokenFor(ctx: Context, ip: String): String =
        ControlTokenPolicy.tokenFor(ip, getControlToken(ctx), getTokenOverLan(ctx))

    /** BeamLink pairing key (desktop link_key); Direct UDP seals every packet with it and does not start without it. */
    fun getLinkKey(ctx: Context): String =
        prefs(ctx).getString("link_key", "")?.trim().orEmpty()

    fun hasUsableLinkKey(ctx: Context): Boolean =
        getLinkKey(ctx).length >= BeamLinkUdpPacket.MIN_KEY_CHARS

    fun getCaptureMode(ctx: Context): CaptureMode =
        CaptureMode.fromKey(prefs(ctx).getString("capture_mode", CaptureMode.HOST_BRIDGE.key))

    fun setCaptureMode(ctx: Context, mode: CaptureMode) {
        prefs(ctx).edit().putString("capture_mode", mode.key).apply()
    }

    fun getRouteToBeamOnStart(ctx: Context): Boolean =
        prefs(ctx).getBoolean("route_to_beam_on_start", true)

    fun setRouteToBeamOnStart(ctx: Context, forceBeam: Boolean) {
        prefs(ctx).edit().putBoolean("route_to_beam_on_start", forceBeam).apply()
    }

    fun saveNetworkSettings(
        ctx: Context,
        sonosIp: String,
        preferredHost: String,
        macLan: String,
        macTs: String,
        winLan: String,
        winTs: String,
        token: String,
        tokenOverLan: Boolean,
        linkKey: String
    ) {
        val rawHost = preferredHost.trim()
        val normHost = when (rawHost.lowercase()) {
            "", "auto" -> "auto"
            "mac", "macos" -> "mac"
            "win", "windows", "pc" -> "windows"
            else -> rawHost
        }
        prefs(ctx).edit()
            .putString("sonos_ip", sonosIp.trim())
            .putString("preferred_host", normHost)
            .putString("mac_lan_ip", macLan.trim())
            .putString("mac_ts_ip", macTs.trim())
            .putString("win_lan_ip", winLan.trim())
            .putString("win_ts_ip", winTs.trim())
            .putString("control_token", token.trim())
            .putBoolean("token_over_lan", tokenOverLan)
            .putString("link_key", linkKey.trim())
            .apply()
    }

    fun loadCachedState(ctx: Context): BeamUiState {
        val p = prefs(ctx)
        return BeamUiState(
            streaming = p.getBoolean("st_streaming", false),
            connecting = p.getBoolean("st_connecting", false),
            directUdpLocal = p.getBoolean("st_direct_udp_local", false),
            transport = p.getString("st_transport", "Standby") ?: "Standby",
            hostName = p.getString("st_host_name", "") ?: "",
            hostIp = p.getString("st_host_ip", "") ?: "",
            outputRoute = p.getString("st_output_route", "→ Beam") ?: "→ Beam",
            pixelGain = p.getFloat("st_pixel_gain", 1.0f).toDouble(),
            pixelMuted = p.getBoolean("st_pixel_muted", false),
            duplicateOnPixel = p.getBoolean("st_dup", false),
            bufferMs = p.getInt("st_buffer_ms", 50),
            statusDetail = p.getString("st_status", "Standby") ?: "Standby",
            sonosOnline = p.getBoolean("st_sonos_online", false),
            sonosRoom = p.getString("st_sonos_room", "Beam") ?: "Beam",
            sonosRincon = p.getString("st_sonos_rincon", "") ?: "",
            sonosVolume = p.getInt("st_sonos_vol", 14),
            sonosMuted = p.getBoolean("st_sonos_muted", false),
            sonosIsTv = p.getBoolean("st_sonos_is_tv", true),
            sonosAudioIn = p.getString("st_sonos_audio_in", "Checking…") ?: "Checking…",
            sonosNight = p.getBoolean("st_sonos_night", false),
            sonosSpeech = p.getBoolean("st_sonos_speech", false),
            sonosLoudness = p.getBoolean("st_sonos_loudness", false),
            sonosBass = p.getInt("st_sonos_bass", 0),
            sonosTreble = p.getInt("st_sonos_treble", 0),
            sonosHeight = p.getInt("st_sonos_height", 0),
            lastError = p.getString("st_last_error", "") ?: ""
        )
    }

    fun saveCachedState(ctx: Context, s: BeamUiState) {
        prefs(ctx).edit()
            .putBoolean("st_streaming", s.streaming)
            .putBoolean("st_connecting", s.connecting)
            .putBoolean("st_direct_udp_local", s.directUdpLocal)
            .putString("st_transport", s.transport)
            .putString("st_host_name", s.hostName)
            .putString("st_host_ip", s.hostIp)
            .putString("st_output_route", s.outputRoute)
            .putFloat("st_pixel_gain", s.pixelGain.toFloat())
            .putBoolean("st_pixel_muted", s.pixelMuted)
            .putBoolean("st_dup", s.duplicateOnPixel)
            .putInt("st_buffer_ms", s.bufferMs)
            .putString("st_status", s.statusDetail)
            .putBoolean("st_sonos_online", s.sonosOnline)
            .putString("st_sonos_room", s.sonosRoom)
            .putString("st_sonos_rincon", s.sonosRincon)
            .putInt("st_sonos_vol", s.sonosVolume)
            .putBoolean("st_sonos_muted", s.sonosMuted)
            .putBoolean("st_sonos_is_tv", s.sonosIsTv)
            .putString("st_sonos_audio_in", s.sonosAudioIn)
            .putBoolean("st_sonos_night", s.sonosNight)
            .putBoolean("st_sonos_speech", s.sonosSpeech)
            .putBoolean("st_sonos_loudness", s.sonosLoudness)
            .putInt("st_sonos_bass", s.sonosBass)
            .putInt("st_sonos_treble", s.sonosTreble)
            .putInt("st_sonos_height", s.sonosHeight)
            .putString("st_last_error", s.lastError)
            .apply()
    }
}
