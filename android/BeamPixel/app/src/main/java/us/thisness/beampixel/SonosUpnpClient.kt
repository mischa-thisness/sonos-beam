package us.thisness.beampixel

import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.withContext
import java.net.HttpURLConnection
import java.net.URL

data class SonosStatus(
    val online: Boolean,
    val roomName: String = "Beam",
    val rincon: String = "",
    val audioInLabel: String = "Offline",
    val volume: Int = 14,
    val muted: Boolean = false,
    val isTvSource: Boolean = true,
    val nightMode: Boolean = false,
    val speechEnhancement: Boolean = false,
    val loudness: Boolean = false,
    val bass: Int = 0,
    val treble: Int = 0,
    val height: Int = 0
)

object SonosUpnpClient {
    private const val SONOS_PORT = 1400

    suspend fun pollStatus(ip: String): SonosStatus = coroutineScope {
        if (ip.isBlank()) return@coroutineScope SonosStatus(online = false, audioInLabel = "Set Sonos IP in Settings")
        val zp = withContext(Dispatchers.IO) { httpGet(ip, "/status/zp", 1200) }
            ?: return@coroutineScope SonosStatus(online = false)

        val room = SonosXmlParser.xmlTag("ZoneName", zp) ?: "Beam"
        val rincon = SonosXmlParser.xmlTag("LocalUID", zp) ?: ""
        val htCode = SonosXmlParser.xmlTag("HTAudioInCode", zp)?.toIntOrNull()
        val htLabel = htCode?.let { SonosXmlParser.decodeHTAudioIn(it) } ?: "Connected"

        val volJob = async(Dispatchers.IO) {
            soap(ip, "/MediaRenderer/RenderingControl/Control", "RenderingControl", "GetVolume", "<InstanceID>0</InstanceID><Channel>Master</Channel>")
        }
        val muteJob = async(Dispatchers.IO) {
            soap(ip, "/MediaRenderer/RenderingControl/Control", "RenderingControl", "GetMute", "<InstanceID>0</InstanceID><Channel>Master</Channel>")
        }
        val mediaJob = async(Dispatchers.IO) {
            soap(ip, "/MediaRenderer/AVTransport/Control", "AVTransport", "GetMediaInfo", "<InstanceID>0</InstanceID>")
        }
        val nightJob = async(Dispatchers.IO) {
            soap(ip, "/MediaRenderer/RenderingControl/Control", "RenderingControl", "GetEQ", "<InstanceID>0</InstanceID><EQType>NightMode</EQType>")
        }
        val speechJob = async(Dispatchers.IO) {
            soap(ip, "/MediaRenderer/RenderingControl/Control", "RenderingControl", "GetEQ", "<InstanceID>0</InstanceID><EQType>DialogLevel</EQType>")
        }
        val loudJob = async(Dispatchers.IO) {
            soap(ip, "/MediaRenderer/RenderingControl/Control", "RenderingControl", "GetLoudness", "<InstanceID>0</InstanceID><Channel>Master</Channel>")
        }
        val bassJob = async(Dispatchers.IO) {
            soap(ip, "/MediaRenderer/RenderingControl/Control", "RenderingControl", "GetBass", "<InstanceID>0</InstanceID>")
        }
        val trebleJob = async(Dispatchers.IO) {
            soap(ip, "/MediaRenderer/RenderingControl/Control", "RenderingControl", "GetTreble", "<InstanceID>0</InstanceID>")
        }
        val heightJob = async(Dispatchers.IO) {
            soap(ip, "/MediaRenderer/RenderingControl/Control", "RenderingControl", "GetEQ", "<InstanceID>0</InstanceID><EQType>HeightChannelLevel</EQType>")
        }

        val vol = volJob.await()?.let { SonosXmlParser.xmlTag("CurrentVolume", it)?.toIntOrNull() } ?: 14
        val muted = muteJob.await()?.let { SonosXmlParser.xmlTag("CurrentMute", it) == "1" } ?: false
        val uri = mediaJob.await()?.let { SonosXmlParser.xmlTag("CurrentURI", it) } ?: ""
        val night = nightJob.await()?.let { SonosXmlParser.xmlTag("CurrentValue", it) == "1" } ?: false
        val speech = speechJob.await()?.let { SonosXmlParser.xmlTag("CurrentValue", it) == "1" } ?: false
        val loud = loudJob.await()?.let { SonosXmlParser.xmlTag("CurrentLoudness", it) == "1" } ?: false
        val bass = bassJob.await()?.let { SonosXmlParser.xmlTag("CurrentBass", it)?.toIntOrNull() } ?: 0
        val treble = trebleJob.await()?.let { SonosXmlParser.xmlTag("CurrentTreble", it)?.toIntOrNull() } ?: 0
        val height = heightJob.await()?.let { SonosXmlParser.xmlTag("CurrentValue", it)?.toIntOrNull() } ?: 0

        SonosStatus(
            online = true,
            roomName = room,
            rincon = rincon,
            audioInLabel = htLabel,
            volume = vol,
            muted = muted,
            isTvSource = uri.startsWith("x-sonos-htastream:"),
            nightMode = night,
            speechEnhancement = speech,
            loudness = loud,
            bass = bass,
            treble = treble,
            height = height
        )
    }

    suspend fun setVolume(ip: String, target: Int): Boolean = withContext(Dispatchers.IO) {
        val v = target.coerceIn(0, 100)
        soap(
            ip,
            "/MediaRenderer/RenderingControl/Control",
            "RenderingControl",
            "SetVolume",
            "<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredVolume>$v</DesiredVolume>"
        ) != null
    }

    suspend fun adjustVolume(ip: String, delta: Int): Int? = withContext(Dispatchers.IO) {
        if (delta > 0) {
            soap(
                ip,
                "/MediaRenderer/RenderingControl/Control",
                "RenderingControl",
                "SetMute",
                "<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredMute>0</DesiredMute>"
            )
        }
        val resp = soap(
            ip,
            "/MediaRenderer/RenderingControl/Control",
            "RenderingControl",
            "SetRelativeVolume",
            "<InstanceID>0</InstanceID><Channel>Master</Channel><Adjustment>$delta</Adjustment>"
        ) ?: return@withContext null
        SonosXmlParser.xmlTag("NewVolume", resp)?.toIntOrNull()
    }

    suspend fun setMute(ip: String, muted: Boolean): Boolean = withContext(Dispatchers.IO) {
        val v = if (muted) 1 else 0
        soap(
            ip,
            "/MediaRenderer/RenderingControl/Control",
            "RenderingControl",
            "SetMute",
            "<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredMute>$v</DesiredMute>"
        ) != null
    }

    suspend fun switchToOpticalTv(ip: String, rincon: String): Boolean = withContext(Dispatchers.IO) {
        if (ip.isBlank()) return@withContext false
        val effectiveRincon = if (rincon.isBlank()) {
            httpGet(ip, "/status/zp", 1200)?.let { SonosXmlParser.xmlTag("LocalUID", it) } ?: ""
        } else {
            rincon
        }
        if (effectiveRincon.isBlank()) return@withContext false
        soap(ip, "/MediaRenderer/AVTransport/Control", "AVTransport", "BecomeCoordinatorOfStandaloneGroup", "<InstanceID>0</InstanceID>")
        val uri = SonosXmlParser.xmlEscape("x-sonos-htastream:$effectiveRincon:spdif")
        val ok = soap(
            ip,
            "/MediaRenderer/AVTransport/Control",
            "AVTransport",
            "SetAVTransportURI",
            "<InstanceID>0</InstanceID><CurrentURI>$uri</CurrentURI><CurrentURIMetaData></CurrentURIMetaData>"
        ) != null
        soap(ip, "/MediaRenderer/AVTransport/Control", "AVTransport", "Play", "<InstanceID>0</InstanceID><Speed>1</Speed>")
        soap(ip, "/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetMute", "<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredMute>0</DesiredMute>")
        soap(ip, "/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetEQ", "<InstanceID>0</InstanceID><EQType>AudioDelay</EQType><DesiredValue>0</DesiredValue>")
        ok
    }

    suspend fun setNightMode(ip: String, on: Boolean): Boolean = withContext(Dispatchers.IO) {
        soap(
            ip,
            "/MediaRenderer/RenderingControl/Control",
            "RenderingControl",
            "SetEQ",
            "<InstanceID>0</InstanceID><EQType>NightMode</EQType><DesiredValue>${if (on) 1 else 0}</DesiredValue>"
        ) != null
    }

    suspend fun setSpeechEnhancement(ip: String, on: Boolean): Boolean = withContext(Dispatchers.IO) {
        soap(
            ip,
            "/MediaRenderer/RenderingControl/Control",
            "RenderingControl",
            "SetEQ",
            "<InstanceID>0</InstanceID><EQType>DialogLevel</EQType><DesiredValue>${if (on) 1 else 0}</DesiredValue>"
        ) != null
    }

    suspend fun setLoudness(ip: String, on: Boolean): Boolean = withContext(Dispatchers.IO) {
        soap(
            ip,
            "/MediaRenderer/RenderingControl/Control",
            "RenderingControl",
            "SetLoudness",
            "<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredLoudness>${if (on) 1 else 0}</DesiredLoudness>"
        ) != null
    }

    suspend fun applyPreset(ip: String, preset: SonosPreset): Boolean = withContext(Dispatchers.IO) {
        soap(ip, "/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetBass", "<InstanceID>0</InstanceID><DesiredBass>${preset.bass}</DesiredBass>")
        soap(ip, "/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetTreble", "<InstanceID>0</InstanceID><DesiredTreble>${preset.treble}</DesiredTreble>")
        soap(ip, "/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetEQ", "<InstanceID>0</InstanceID><EQType>HeightChannelLevel</EQType><DesiredValue>${preset.height}</DesiredValue>")
        soap(ip, "/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetLoudness", "<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredLoudness>${if (preset.loudness) 1 else 0}</DesiredLoudness>")
        soap(ip, "/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetEQ", "<InstanceID>0</InstanceID><EQType>NightMode</EQType><DesiredValue>${if (preset.night) 1 else 0}</DesiredValue>")
        soap(ip, "/MediaRenderer/RenderingControl/Control", "RenderingControl", "SetEQ", "<InstanceID>0</InstanceID><EQType>DialogLevel</EQType><DesiredValue>${if (preset.speech) 1 else 0}</DesiredValue>") != null
    }

    private fun httpGet(ip: String, path: String, timeoutMs: Int): String? {
        var conn: HttpURLConnection? = null
        return try {
            conn = (URL("http://$ip:$SONOS_PORT$path").openConnection() as HttpURLConnection).apply {
                requestMethod = "GET"
                connectTimeout = timeoutMs
                readTimeout = timeoutMs
                useCaches = false
            }
            if (conn.responseCode in 200..299) {
                conn.inputStream.bufferedReader().use { it.readText() }
            } else {
                null
            }
        } catch (_: Exception) {
            null
        } finally {
            conn?.disconnect()
        }
    }

    private fun soap(ip: String, path: String, service: String, action: String, bodyXml: String, timeoutMs: Int = 1800): String? {
        val payload = """<?xml version="1.0" encoding="utf-8"?>
<s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/" s:encodingStyle="http://schemas.xmlsoap.org/soap/encoding/">
  <s:Body><u:$action xmlns:u="urn:schemas-upnp-org:service:$service:1">$bodyXml</u:$action></s:Body>
</s:Envelope>""".toByteArray(Charsets.UTF_8)

        var conn: HttpURLConnection? = null
        return try {
            conn = (URL("http://$ip:$SONOS_PORT$path").openConnection() as HttpURLConnection).apply {
                requestMethod = "POST"
                connectTimeout = timeoutMs
                readTimeout = timeoutMs
                doOutput = true
                useCaches = false
                setRequestProperty("Content-Type", "text/xml; charset=\"utf-8\"")
                setRequestProperty("SOAPACTION", "\"urn:schemas-upnp-org:service:$service:1#$action\"")
                setFixedLengthStreamingMode(payload.size)
            }
            conn.outputStream.use { it.write(payload) }
            if (conn.responseCode in 200..299) {
                conn.inputStream.bufferedReader().use { it.readText() }
            } else {
                null
            }
        } catch (_: Exception) {
            null
        } finally {
            conn?.disconnect()
        }
    }
}
