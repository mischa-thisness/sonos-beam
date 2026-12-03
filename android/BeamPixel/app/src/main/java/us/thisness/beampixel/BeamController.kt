package us.thisness.beampixel

import android.content.Context
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.withContext
import java.util.concurrent.CopyOnWriteArrayList

object BeamController {
    private val listeners = CopyOnWriteArrayList<(BeamUiState) -> Unit>()

    fun addListener(listener: (BeamUiState) -> Unit) {
        listeners.addIfAbsent(listener)
    }

    fun removeListener(listener: (BeamUiState) -> Unit) {
        listeners.remove(listener)
    }

    // Speaker commands the Beam refused or never answered, as a short message for the UI.
    private val errorListeners = CopyOnWriteArrayList<(String) -> Unit>()

    fun addErrorListener(listener: (String) -> Unit) {
        errorListeners.addIfAbsent(listener)
    }

    fun removeErrorListener(listener: (String) -> Unit) {
        errorListeners.remove(listener)
    }

    private fun reportSonosFailure(what: String) {
        val message = "Beam didn't accept $what"
        errorListeners.forEach { it(message) }
    }

    fun getCachedState(ctx: Context): BeamUiState {
        val cached = BeamPrefs.loadCachedState(ctx)
        if (DirectUdpAudioService.isRunning.get()) {
            return cached.copy(
                streaming = true,
                connecting = false,
                directUdpLocal = true,
                transport = "Direct UDP",
                hostName = DirectUdpAudioService.activeTargetHost.ifBlank { cached.hostName },
                hostIp = DirectUdpAudioService.activeTargetIp.ifBlank { cached.hostIp },
                statusDetail = "48kHz Direct UDP → ${DirectUdpAudioService.activeTargetHost.ifBlank { cached.hostName }}"
            )
        }
        return cached
    }

    private fun commitAndNotify(ctx: Context, state: BeamUiState) {
        BeamPrefs.saveCachedState(ctx, state)
        BeamToggleWidgetProvider.updateAll(ctx, state)
        BeamControlWidgetProvider.updateAll(ctx, state)
        BeamQuickTileService.requestRefresh(ctx)
        for (l in listeners) {
            try {
                l(state)
            } catch (_: Exception) {
            }
        }
    }

    fun onDirectUdpStateChanged(ctx: Context, running: Boolean, hostName: String, hostIp: String) {
        val prev = BeamPrefs.loadCachedState(ctx)
        val next = if (running) {
            prev.copy(
                streaming = true,
                connecting = false,
                directUdpLocal = true,
                transport = "Direct UDP",
                hostName = hostName,
                hostIp = hostIp,
                statusDetail = "48kHz Direct UDP → $hostName",
                lastError = ""
            )
        } else {
            prev.copy(
                streaming = false,
                connecting = false,
                directUdpLocal = false,
                transport = "Standby",
                statusDetail = "Standby"
            )
        }
        commitAndNotify(ctx, next)
    }

    suspend fun refreshAll(ctx: Context): BeamUiState = coroutineScope {
        val prev = getCachedState(ctx)
        val sonosIp = BeamPrefs.getSonosIp(ctx)
        val hostDeferred = async(Dispatchers.IO) { BeamHostClient.discoverBestHost(ctx) }
        val sonosDeferred = async(Dispatchers.IO) { SonosUpnpClient.pollStatus(sonosIp) }

        val host = hostDeferred.await()
        val sonos = sonosDeferred.await()
        val udpLocal = DirectUdpAudioService.isRunning.get()

        var next = prev.copy(
            sonosOnline = sonos.online,
            sonosRoom = if (sonos.online) sonos.roomName else prev.sonosRoom,
            sonosRincon = if (sonos.online) sonos.rincon else prev.sonosRincon,
            sonosVolume = if (sonos.online) sonos.volume else prev.sonosVolume,
            sonosMuted = if (sonos.online) sonos.muted else prev.sonosMuted,
            sonosIsTv = if (sonos.online) sonos.isTvSource else prev.sonosIsTv,
            sonosAudioIn = if (sonos.online) sonos.audioInLabel else "Offline",
            sonosNight = if (sonos.online) sonos.nightMode else prev.sonosNight,
            sonosSpeech = if (sonos.online) sonos.speechEnhancement else prev.sonosSpeech,
            sonosLoudness = if (sonos.online) sonos.loudness else prev.sonosLoudness,
            sonosBass = if (sonos.online) sonos.bass else prev.sonosBass,
            sonosTreble = if (sonos.online) sonos.treble else prev.sonosTreble,
            sonosHeight = if (sonos.online) sonos.height else prev.sonosHeight
        )

        next = if (host != null) {
            next.copy(
                streaming = udpLocal || host.pixelStreaming,
                connecting = !udpLocal && host.pixelConnecting,
                directUdpLocal = udpLocal,
                transport = if (udpLocal) "Direct UDP" else host.pixelTransport,
                hostName = host.hostName,
                hostIp = host.ip,
                outputRoute = host.pixelOutputRoute,
                pixelGain = host.pixelGain,
                pixelMuted = host.pixelMuted,
                duplicateOnPixel = host.pixelDup,
                bufferMs = host.pixelBufferMs,
                statusDetail = if (udpLocal) "48kHz Direct UDP → ${DirectUdpAudioService.activeTargetHost}" else host.pixelStatus,
                lastError = ""
            )
        } else {
            next.copy(
                streaming = udpLocal,
                connecting = false,
                directUdpLocal = udpLocal,
                transport = if (udpLocal) "Direct UDP" else "Host Offline",
                statusDetail = if (udpLocal) "48kHz Direct UDP → ${DirectUdpAudioService.activeTargetHost}" else "No desktop host reachable on :18420",
                lastError = if (udpLocal) "" else "Start Beam.app (Mac) or BeamWin (PC)"
            )
        }

        commitAndNotify(ctx, next)
        next
    }

    /**
     * Toggles Pixel -> Sonos Beam streaming.
     * Returns true if Direct UDP consent UI needs to be launched by caller.
     */
    suspend fun toggleStream(ctx: Context): Boolean {
        val cur = getCachedState(ctx)

        // If local Direct UDP service is active, always stop it cleanly
        if (DirectUdpAudioService.isRunning.get()) {
            DirectUdpAudioService.stop(ctx)
            return false
        }

        val mode = BeamPrefs.getCaptureMode(ctx)
        if (mode == CaptureMode.DIRECT_UDP) {
            // Ensure Beam switches to Optical TV if requested
            if (BeamPrefs.getRouteToBeamOnStart(ctx)) {
                val sonosIp = BeamPrefs.getSonosIp(ctx)
                SonosUpnpClient.switchToOpticalTv(sonosIp, cur.sonosRincon)
            }
            return true // caller opens DirectCastConsentActivity
        }

        // Host Bridge Mode (All Apps, zero popups, mutes Pixel speaker)
        val host = BeamHostClient.discoverBestHost(ctx)
        if (host == null) {
            commitAndNotify(
                ctx,
                cur.copy(
                    streaming = false,
                    connecting = false,
                    statusDetail = "Desktop host offline (configure IP in Settings)",
                    lastError = "No host reachable on :18420"
                )
            )
            return false
        }

        val token = BeamPrefs.controlTokenFor(ctx, host.ip)
        val shouldStop = host.pixelStreaming || host.pixelConnecting
        if (shouldStop) {
            commitAndNotify(ctx, cur.copy(connecting = false, statusDetail = "Stopping on ${host.hostName}…"))
            val res = BeamHostClient.stopStream(host.ip, token)
            val updated = applyHostStatus(cur, host, res)
            commitAndNotify(ctx, updated)
        } else {
            val forceBeam = BeamPrefs.getRouteToBeamOnStart(ctx)
            commitAndNotify(
                ctx,
                cur.copy(
                    connecting = true,
                    hostName = host.hostName,
                    hostIp = host.ip,
                    statusDetail = "Connecting via ${host.hostName}…",
                    lastError = ""
                )
            )
            val res = BeamHostClient.startStream(host.ip, token, forceBeam = forceBeam)
            val updated = applyHostStatus(cur, host, res)
            commitAndNotify(ctx, updated)
        }
        return false
    }

    suspend fun setPixelGain(ctx: Context, gain: Double) {
        val cur = getCachedState(ctx)
        val hostIp = resolveHostIp(ctx, cur) ?: return
        val res = BeamHostClient.setGain(hostIp, BeamPrefs.controlTokenFor(ctx, hostIp), gain)
        if (res != null) {
            commitAndNotify(ctx, cur.copy(pixelGain = res.gain, pixelMuted = res.muted))
        }
    }

    suspend fun togglePixelMute(ctx: Context) {
        val cur = getCachedState(ctx)
        val hostIp = resolveHostIp(ctx, cur) ?: return
        val res = BeamHostClient.setMuted(hostIp, BeamPrefs.controlTokenFor(ctx, hostIp), !cur.pixelMuted)
        if (res != null) {
            commitAndNotify(ctx, cur.copy(pixelMuted = res.muted))
        }
    }

    suspend fun setPixelBuffer(ctx: Context, ms: Int) {
        val cur = getCachedState(ctx)
        val hostIp = resolveHostIp(ctx, cur) ?: return
        val res = BeamHostClient.setBufferMs(hostIp, BeamPrefs.controlTokenFor(ctx, hostIp), ms)
        if (res != null) {
            commitAndNotify(ctx, cur.copy(bufferMs = res.targetBufferMs))
        }
    }

    suspend fun togglePixelDup(ctx: Context) {
        val cur = getCachedState(ctx)
        val hostIp = resolveHostIp(ctx, cur) ?: return
        val res = BeamHostClient.setDup(hostIp, BeamPrefs.controlTokenFor(ctx, hostIp), !cur.duplicateOnPixel)
        if (res != null) {
            commitAndNotify(ctx, cur.copy(duplicateOnPixel = res.duplicateOnPixel, statusDetail = res.statusDetail))
        }
    }

    suspend fun adjustSonosVolume(ctx: Context, delta: Int) {
        val cur = getCachedState(ctx)
        val ip = BeamPrefs.getSonosIp(ctx)
        val newVol = SonosUpnpClient.adjustVolume(ip, delta)
        if (newVol != null) {
            commitAndNotify(
                ctx,
                cur.copy(
                    sonosOnline = true,
                    sonosVolume = newVol,
                    sonosMuted = if (delta > 0) false else cur.sonosMuted
                )
            )
        } else {
            reportSonosFailure("the volume change")
        }
    }

    suspend fun setSonosVolume(ctx: Context, volume: Int) {
        val cur = getCachedState(ctx)
        val ip = BeamPrefs.getSonosIp(ctx)
        val clamped = volume.coerceIn(0, 100)
        commitAndNotify(ctx, cur.copy(sonosVolume = clamped))
        if (!SonosUpnpClient.setVolume(ip, clamped)) {
            // Roll the optimistic value back unless a newer change already replaced it.
            val now = getCachedState(ctx)
            if (now.sonosVolume == clamped) {
                commitAndNotify(ctx, now.copy(sonosVolume = cur.sonosVolume))
            }
            reportSonosFailure("volume $clamped")
        }
    }

    suspend fun toggleSonosMute(ctx: Context) {
        val cur = getCachedState(ctx)
        val ip = BeamPrefs.getSonosIp(ctx)
        val desired = !cur.sonosMuted
        if (SonosUpnpClient.setMute(ip, desired)) {
            commitAndNotify(ctx, cur.copy(sonosOnline = true, sonosMuted = desired))
        } else {
            reportSonosFailure(if (desired) "mute" else "unmute")
        }
    }

    suspend fun switchSonosOptical(ctx: Context) {
        val cur = getCachedState(ctx)
        val ip = BeamPrefs.getSonosIp(ctx)
        if (SonosUpnpClient.switchToOpticalTv(ip, cur.sonosRincon)) {
            commitAndNotify(ctx, cur.copy(sonosOnline = true, sonosIsTv = true, sonosMuted = false))
        } else {
            reportSonosFailure("the switch to TV")
        }
    }

    suspend fun toggleSonosNight(ctx: Context) {
        val cur = getCachedState(ctx)
        val ip = BeamPrefs.getSonosIp(ctx)
        val desired = !cur.sonosNight
        if (SonosUpnpClient.setNightMode(ip, desired)) {
            commitAndNotify(ctx, cur.copy(sonosOnline = true, sonosNight = desired))
        } else {
            reportSonosFailure("night mode")
        }
    }

    suspend fun toggleSonosSpeech(ctx: Context) {
        val cur = getCachedState(ctx)
        val ip = BeamPrefs.getSonosIp(ctx)
        val desired = !cur.sonosSpeech
        if (SonosUpnpClient.setSpeechEnhancement(ip, desired)) {
            commitAndNotify(ctx, cur.copy(sonosOnline = true, sonosSpeech = desired))
        } else {
            reportSonosFailure("speech enhancement")
        }
    }

    suspend fun toggleSonosLoudness(ctx: Context) {
        val cur = getCachedState(ctx)
        val ip = BeamPrefs.getSonosIp(ctx)
        val desired = !cur.sonosLoudness
        if (SonosUpnpClient.setLoudness(ip, desired)) {
            commitAndNotify(ctx, cur.copy(sonosOnline = true, sonosLoudness = desired))
        } else {
            reportSonosFailure("loudness")
        }
    }

    suspend fun applySonosPreset(ctx: Context, presetId: String) {
        val preset = SonosPresets.byId(presetId) ?: return
        val cur = getCachedState(ctx)
        val ip = BeamPrefs.getSonosIp(ctx)
        if (SonosUpnpClient.applyPreset(ip, preset)) {
            commitAndNotify(
                ctx,
                cur.copy(
                    sonosOnline = true,
                    sonosBass = preset.bass,
                    sonosTreble = preset.treble,
                    sonosHeight = preset.height,
                    sonosLoudness = preset.loudness,
                    sonosNight = preset.night,
                    sonosSpeech = preset.speech
                )
            )
        } else {
            reportSonosFailure("the ${preset.label} preset")
        }
    }

    private suspend fun resolveHostIp(ctx: Context, cur: BeamUiState): String? {
        if (cur.hostIp.isNotBlank()) return cur.hostIp
        return withContext(Dispatchers.IO) { BeamHostClient.discoverBestHost(ctx)?.ip }
    }

    private fun applyHostStatus(cur: BeamUiState, host: HostProbeResult, res: PixelHostStatus?): BeamUiState {
        if (res == null) {
            return cur.copy(
                connecting = false,
                statusDetail = "${host.hostName} did not respond",
                lastError = "Check network or token"
            )
        }
        if (!res.ok) {
            val errMsg = when (res.error) {
                "unauthorized" -> "Auth rejected — check X-Beam-Token / IP allowlist"
                else -> res.error.ifBlank { "Host rejected request" }
            }
            return cur.copy(
                streaming = false,
                connecting = false,
                statusDetail = errMsg,
                lastError = errMsg
            )
        }
        return cur.copy(
            streaming = res.streaming,
            connecting = res.connecting,
            directUdpLocal = false,
            transport = res.transport,
            hostName = host.hostName,
            hostIp = host.ip,
            outputRoute = res.outputRoute,
            pixelGain = res.gain,
            pixelMuted = res.muted,
            duplicateOnPixel = res.duplicateOnPixel,
            bufferMs = res.targetBufferMs,
            statusDetail = res.statusDetail,
            lastError = if (res.state == "error") res.statusDetail else ""
        )
    }
}
