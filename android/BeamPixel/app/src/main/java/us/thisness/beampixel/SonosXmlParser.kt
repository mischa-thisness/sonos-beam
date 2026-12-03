package us.thisness.beampixel

data class SonosPreset(
    val id: String,
    val label: String,
    val bass: Int,
    val treble: Int,
    val height: Int,
    val loudness: Boolean,
    val night: Boolean,
    val speech: Boolean
)

object SonosPresets {
    val all: List<SonosPreset> = listOf(
        SonosPreset("flat", "Flat", 0, 0, 0, loudness = false, night = false, speech = false),
        SonosPreset("music", "Music", 2, 2, 0, loudness = true, night = false, speech = false),
        SonosPreset("cinema", "Cinema", 3, 2, 4, loudness = true, night = false, speech = true),
        SonosPreset("night", "Night", -2, 0, 0, loudness = false, night = true, speech = true),
        SonosPreset("voice", "Voice", -2, 3, 0, loudness = false, night = false, speech = true)
    )

    fun byId(id: String): SonosPreset? = all.firstOrNull { it.id.equals(id, ignoreCase = true) }

    fun matchId(bass: Int, treble: Int, height: Int, loudness: Boolean, night: Boolean, speech: Boolean): String =
        all.firstOrNull {
            it.bass == bass && it.treble == treble && it.height == height &&
                it.loudness == loudness && it.night == night && it.speech == speech
        }?.id ?: ""
}

object SonosXmlParser {
    /**
     * The shared "online" test: /status/zp answered with a Sonos status document. Any other answer
     * on :1400 (another device, an error page) is not a speaker. Same rule as BeamWin, Beam.app and
     * the MCP server (docs/ARCHITECTURE.md, shared predicates).
     */
    fun isZonePlayerStatus(xml: String?): Boolean =
        xml != null && xml.contains("<ZPSupportInfo", ignoreCase = true)

    fun xmlTag(tag: String, xml: String): String? {
        val open = "<$tag>"
        val close = "</$tag>"
        val start = xml.indexOf(open)
        if (start < 0) return null
        val contentStart = start + open.length
        val end = xml.indexOf(close, contentStart)
        if (end < 0) return null
        return xml.substring(contentStart, end).trim()
    }

    fun xmlEscape(s: String): String = s
        .replace("&", "&amp;")
        .replace("<", "&lt;")
        .replace(">", "&gt;")
        .replace("\"", "&quot;")
        .replace("'", "&apos;")

    fun decodeHTAudioIn(code: Int): String = when (code) {
        0 -> "No Signal"
        2 -> "Stereo PCM 2.0"
        7 -> "Dolby 2.0"
        18 -> "Dolby 5.1"
        21 -> "Other Source"
        22 -> "Silence"
        33554434 -> "Stereo PCM 2.0"
        33554450 -> "Dolby 5.1"
        33554454 -> "Silence"
        50331650 -> "LPCM 5.1"
        50331654 -> "LPCM 7.1"
        83886098, 117440530, 150994962 -> "Dolby Atmos"
        else -> "Code $code"
    }
}
