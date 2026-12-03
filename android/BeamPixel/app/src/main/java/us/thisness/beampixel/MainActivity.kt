package us.thisness.beampixel

import android.app.StatusBarManager
import android.appwidget.AppWidgetManager
import android.content.ComponentName
import android.graphics.drawable.Icon
import android.os.Build
import android.os.Bundle
import android.view.LayoutInflater
import android.widget.CheckBox
import android.widget.EditText
import android.widget.ImageView
import android.widget.SeekBar
import android.widget.TextView
import android.widget.Toast
import androidx.appcompat.app.AlertDialog
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.ContextCompat
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch

class MainActivity : AppCompatActivity() {

    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
    private var pollJob: Job? = null
    private var draggingPixelGain = false
    private var draggingSonosVol = false

    private lateinit var txtHeaderTitle: TextView
    private lateinit var txtHeaderSubtitle: TextView
    private lateinit var imgStreamDot: ImageView
    private lateinit var txtHostBadge: TextView
    private lateinit var txtStreamStatus: TextView
    private lateinit var btnStreamToggle: TextView
    private lateinit var btnModeHost: TextView
    private lateinit var btnModeUdp: TextView
    private lateinit var txtModeHint: TextView
    private lateinit var btnPixelMute: TextView
    private lateinit var seekPixelGain: SeekBar
    private lateinit var txtPixelGain: TextView
    private lateinit var btnBuf35: TextView
    private lateinit var btnBuf50: TextView
    private lateinit var btnBuf80: TextView
    private lateinit var btnPixelDup: TextView
    private lateinit var btnForceBeam: TextView

    private lateinit var imgSonosDot: ImageView
    private lateinit var txtSonosTitle: TextView
    private lateinit var txtSonosAudioIn: TextView
    private lateinit var btnOpticalTv: TextView
    private lateinit var btnSonosMute: TextView
    private lateinit var btnSonosVolDown: TextView
    private lateinit var btnSonosVolUp: TextView
    private lateinit var seekSonosVol: SeekBar
    private lateinit var txtSonosVol: TextView
    private lateinit var presetButtons: Map<String, TextView>
    private lateinit var btnToggleLoudness: TextView
    private lateinit var btnToggleNight: TextView
    private lateinit var btnToggleSpeech: TextView

    private val stateListener: (BeamUiState) -> Unit = { st ->
        runOnUiThread { renderState(st) }
    }

    // The Beam refused or never answered a command: say so instead of leaving the control looking applied.
    private val errorListener: (String) -> Unit = { message ->
        runOnUiThread { Toast.makeText(this, message, Toast.LENGTH_SHORT).show() }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)
        findViewById<TextView>(R.id.txt_footer).text = getString(R.string.footer_text, BuildConfig.VERSION_NAME)

        bindViews()
        wireControls()
        renderState(BeamController.getCachedState(applicationContext))
    }

    override fun onStart() {
        super.onStart()
        BeamController.addListener(stateListener)
        BeamController.addErrorListener(errorListener)
        startPolling()
    }

    override fun onStop() {
        super.onStop()
        pollJob?.cancel()
        BeamController.removeListener(stateListener)
        BeamController.removeErrorListener(errorListener)
    }

    override fun onDestroy() {
        scope.cancel()
        super.onDestroy()
    }

    private fun bindViews() {
        txtHeaderTitle = findViewById(R.id.txt_header_title)
        txtHeaderSubtitle = findViewById(R.id.txt_header_subtitle)
        imgStreamDot = findViewById(R.id.img_stream_dot)
        txtHostBadge = findViewById(R.id.txt_host_badge)
        txtStreamStatus = findViewById(R.id.txt_stream_status)
        btnStreamToggle = findViewById(R.id.btn_stream_toggle)
        btnModeHost = findViewById(R.id.btn_mode_host)
        btnModeUdp = findViewById(R.id.btn_mode_udp)
        txtModeHint = findViewById(R.id.txt_mode_hint)
        btnPixelMute = findViewById(R.id.btn_pixel_mute)
        seekPixelGain = findViewById(R.id.seek_pixel_gain)
        txtPixelGain = findViewById(R.id.txt_pixel_gain)
        btnBuf35 = findViewById(R.id.btn_buf_35)
        btnBuf50 = findViewById(R.id.btn_buf_50)
        btnBuf80 = findViewById(R.id.btn_buf_80)
        btnPixelDup = findViewById(R.id.btn_pixel_dup)
        btnForceBeam = findViewById(R.id.btn_force_beam)

        imgSonosDot = findViewById(R.id.img_sonos_dot)
        txtSonosTitle = findViewById(R.id.txt_sonos_title)
        txtSonosAudioIn = findViewById(R.id.txt_sonos_audio_in)
        btnOpticalTv = findViewById(R.id.btn_optical_tv)
        btnSonosMute = findViewById(R.id.btn_sonos_mute)
        btnSonosVolDown = findViewById(R.id.btn_sonos_vol_down)
        btnSonosVolUp = findViewById(R.id.btn_sonos_vol_up)
        seekSonosVol = findViewById(R.id.seek_sonos_vol)
        txtSonosVol = findViewById(R.id.txt_sonos_vol)

        presetButtons = mapOf(
            "flat" to findViewById(R.id.btn_preset_flat),
            "music" to findViewById(R.id.btn_preset_music),
            "cinema" to findViewById(R.id.btn_preset_cinema),
            "night" to findViewById(R.id.btn_preset_night),
            "voice" to findViewById(R.id.btn_preset_voice)
        )
        btnToggleLoudness = findViewById(R.id.btn_toggle_loudness)
        btnToggleNight = findViewById(R.id.btn_toggle_night)
        btnToggleSpeech = findViewById(R.id.btn_toggle_speech)
    }

    /** The widgets' Play/Stop target depends on the capture mode, so rebuild them when it changes. */
    private fun refreshWidgetActions() {
        BeamToggleWidgetProvider.updateAll(applicationContext)
        BeamControlWidgetProvider.updateAll(applicationContext)
    }

    private fun wireControls() {
        findViewById<TextView>(R.id.btn_refresh).setOnClickListener {
            scope.launch { BeamController.refreshAll(applicationContext) }
        }
        findViewById<TextView>(R.id.btn_settings).setOnClickListener {
            showSettingsDialog()
        }

        btnStreamToggle.setOnClickListener {
            scope.launch {
                val needsConsent = BeamController.toggleStream(applicationContext)
                if (needsConsent) {
                    val cur = BeamController.getCachedState(applicationContext)
                    startActivity(DirectCastConsentActivity.createIntent(this@MainActivity, cur.hostIp, cur.hostName))
                }
            }
        }

        btnModeHost.setOnClickListener {
            BeamPrefs.setCaptureMode(applicationContext, CaptureMode.HOST_BRIDGE)
            renderModeSelector()
            refreshWidgetActions()
        }
        btnModeUdp.setOnClickListener {
            BeamPrefs.setCaptureMode(applicationContext, CaptureMode.DIRECT_UDP)
            renderModeSelector()
            refreshWidgetActions()
        }

        btnPixelMute.setOnClickListener {
            scope.launch { BeamController.togglePixelMute(applicationContext) }
        }

        seekPixelGain.setOnSeekBarChangeListener(object : SeekBar.OnSeekBarChangeListener {
            override fun onProgressChanged(sb: SeekBar?, progress: Int, fromUser: Boolean) {
                if (fromUser) txtPixelGain.text = "$progress%"
            }

            override fun onStartTrackingTouch(sb: SeekBar?) {
                draggingPixelGain = true
            }

            override fun onStopTrackingTouch(sb: SeekBar?) {
                draggingPixelGain = false
                val pct = sb?.progress ?: 100
                scope.launch { BeamController.setPixelGain(applicationContext, pct / 100.0) }
            }
        })

        btnBuf35.setOnClickListener { scope.launch { BeamController.setPixelBuffer(applicationContext, 35) } }
        btnBuf50.setOnClickListener { scope.launch { BeamController.setPixelBuffer(applicationContext, 50) } }
        btnBuf80.setOnClickListener { scope.launch { BeamController.setPixelBuffer(applicationContext, 80) } }
        btnPixelDup.setOnClickListener { scope.launch { BeamController.togglePixelDup(applicationContext) } }

        btnForceBeam.setOnClickListener {
            val next = !BeamPrefs.getRouteToBeamOnStart(applicationContext)
            BeamPrefs.setRouteToBeamOnStart(applicationContext, next)
            renderModeSelector()
            Toast.makeText(
                this,
                if (next) "Will pin host mixer to Sonos Beam Optical" else "Will follow active host output (Beam / Headphones)",
                Toast.LENGTH_SHORT
            ).show()
        }

        // Direct Sonos Beam controls
        btnOpticalTv.setOnClickListener { scope.launch { BeamController.switchSonosOptical(applicationContext) } }
        btnSonosMute.setOnClickListener { scope.launch { BeamController.toggleSonosMute(applicationContext) } }
        btnSonosVolDown.setOnClickListener { scope.launch { BeamController.adjustSonosVolume(applicationContext, -2) } }
        btnSonosVolUp.setOnClickListener { scope.launch { BeamController.adjustSonosVolume(applicationContext, +2) } }

        seekSonosVol.setOnSeekBarChangeListener(object : SeekBar.OnSeekBarChangeListener {
            override fun onProgressChanged(sb: SeekBar?, progress: Int, fromUser: Boolean) {
                if (fromUser) txtSonosVol.text = "$progress%"
            }

            override fun onStartTrackingTouch(sb: SeekBar?) {
                draggingSonosVol = true
            }

            override fun onStopTrackingTouch(sb: SeekBar?) {
                draggingSonosVol = false
                val v = sb?.progress ?: 14
                scope.launch { BeamController.setSonosVolume(applicationContext, v) }
            }
        })

        for ((id, btn) in presetButtons) {
            btn.setOnClickListener {
                scope.launch { BeamController.applySonosPreset(applicationContext, id) }
            }
        }
        btnToggleLoudness.setOnClickListener { scope.launch { BeamController.toggleSonosLoudness(applicationContext) } }
        btnToggleNight.setOnClickListener { scope.launch { BeamController.toggleSonosNight(applicationContext) } }
        btnToggleSpeech.setOnClickListener { scope.launch { BeamController.toggleSonosSpeech(applicationContext) } }

        // Quick Pixel Integration Buttons
        findViewById<TextView>(R.id.btn_add_qs_tile).setOnClickListener { requestAddQuickSettingsTile() }
        findViewById<TextView>(R.id.btn_pin_toggle_widget).setOnClickListener {
            requestPinWidget(BeamToggleWidgetProvider::class.java, "2×1 Toggle Widget")
        }
        findViewById<TextView>(R.id.btn_pin_control_widget).setOnClickListener {
            requestPinWidget(BeamControlWidgetProvider::class.java, "4×2 Control Widget")
        }
    }

    private fun startPolling() {
        pollJob?.cancel()
        pollJob = scope.launch {
            while (true) {
                BeamController.refreshAll(applicationContext)
                delay(4000)
            }
        }
    }

    private fun renderModeSelector() {
        val mode = BeamPrefs.getCaptureMode(applicationContext)
        val isHost = mode == CaptureMode.HOST_BRIDGE
        btnModeHost.setBackgroundResource(if (isHost) R.drawable.bg_pill_active else android.R.color.transparent)
        btnModeHost.setTextColor(ContextCompat.getColor(this, if (isHost) R.color.beam_text_primary else R.color.beam_text_secondary))
        btnModeUdp.setBackgroundResource(if (!isHost) R.drawable.bg_pill_active else android.R.color.transparent)
        btnModeUdp.setTextColor(ContextCompat.getColor(this, if (!isHost) R.color.beam_text_primary else R.color.beam_text_secondary))

        txtModeHint.text = if (isHost) {
            "Host Bridge triggers Mac / Windows scrcpy raw PCM: zero popups, mutes phone speaker, captures all apps."
        } else {
            "Direct UDP streams encrypted 48 kHz BLNK packets (BeamLink pairing key in Settings) straight from Android to UDP :18422 — works even when Wireless ADB is off."
        }

        val forceBeam = BeamPrefs.getRouteToBeamOnStart(applicationContext)
        btnForceBeam.setBackgroundResource(if (forceBeam) R.drawable.bg_pill_active else R.drawable.bg_pill_idle)
        btnForceBeam.text = if (forceBeam) "Pin Beam" else "Follow Host"
    }

    private fun renderState(st: BeamUiState) {
        renderModeSelector()

        txtHeaderTitle.text = "Sonos ${st.sonosRoom}"
        val hostTag = if (st.hostName.isNotBlank()) "${st.hostName} (${st.hostIp})" else "No desktop host found"
        txtHeaderSubtitle.text = "Android · $hostTag"

        imgStreamDot.setImageResource(
            when {
                st.streaming -> R.drawable.dot_green
                st.connecting -> R.drawable.dot_cyan
                st.lastError.isNotEmpty() -> R.drawable.dot_orange
                else -> R.drawable.dot_gray
            }
        )
        txtHostBadge.text = if (st.hostName.isNotBlank()) "${st.hostName} ${st.outputRoute}" else "Offline"
        txtStreamStatus.text = if (st.lastError.isNotEmpty()) st.lastError else st.statusDetail

        when {
            st.streaming -> {
                btnStreamToggle.text = "■  Stop Streaming (${if (st.directUdpLocal) "Direct UDP" else st.transport})"
                btnStreamToggle.setBackgroundResource(R.drawable.bg_pill_danger)
                btnStreamToggle.setTextColor(ContextCompat.getColor(this, R.color.beam_danger))
            }
            st.connecting -> {
                btnStreamToggle.text = "Connecting to ${st.hostName.ifBlank { "Host" }}…"
                btnStreamToggle.setBackgroundResource(R.drawable.bg_pill_idle)
                btnStreamToggle.setTextColor(ContextCompat.getColor(this, R.color.beam_cyan))
            }
            else -> {
                btnStreamToggle.text = "▶  Play Pixel Audio on Sonos Beam"
                btnStreamToggle.setBackgroundResource(R.drawable.bg_pill_active)
                btnStreamToggle.setTextColor(ContextCompat.getColor(this, R.color.beam_text_primary))
            }
        }

        // Pixel mix controls
        btnPixelMute.text = if (st.pixelMuted) "Muted" else "Mix On"
        btnPixelMute.setBackgroundResource(if (st.pixelMuted) R.drawable.bg_pill_danger else R.drawable.bg_pill_idle)
        btnPixelMute.setTextColor(ContextCompat.getColor(this, if (st.pixelMuted) R.color.beam_danger else R.color.beam_text_primary))

        if (!draggingPixelGain) {
            val pct = (st.pixelGain * 100).toInt().coerceIn(0, 150)
            seekPixelGain.progress = pct
            txtPixelGain.text = "$pct%"
        }

        stylePill(btnBuf35, st.bufferMs == 35)
        stylePill(btnBuf50, st.bufferMs == 50)
        stylePill(btnBuf80, st.bufferMs == 80)
        stylePill(btnPixelDup, st.duplicateOnPixel)

        // Direct Sonos Beam section
        imgSonosDot.setImageResource(if (st.sonosOnline) R.drawable.dot_green else R.drawable.dot_orange)
        txtSonosTitle.text = "Sonos ${st.sonosRoom} · Direct LAN"
        val sonosIp = BeamPrefs.getSonosIp(applicationContext)
        txtSonosAudioIn.text = if (st.sonosOnline) "$sonosIp · ${st.sonosAudioIn}" else "$sonosIp · Offline"

        stylePill(btnOpticalTv, st.sonosOnline && st.sonosIsTv)

        btnSonosMute.text = if (st.sonosMuted) "Muted" else "Mute"
        btnSonosMute.setBackgroundResource(if (st.sonosMuted) R.drawable.bg_pill_danger else R.drawable.bg_pill_idle)
        btnSonosMute.setTextColor(ContextCompat.getColor(this, if (st.sonosMuted) R.color.beam_danger else R.color.beam_text_primary))

        if (!draggingSonosVol) {
            seekSonosVol.progress = st.sonosVolume.coerceIn(0, 100)
            txtSonosVol.text = if (st.sonosOnline) (if (st.sonosMuted) "Mute" else "${st.sonosVolume}%") else "--%"
        }

        val activePreset = st.activePresetId
        for ((id, btn) in presetButtons) {
            stylePill(btn, activePreset == id)
        }
        stylePill(btnToggleLoudness, st.sonosLoudness)
        stylePill(btnToggleNight, st.sonosNight)
        stylePill(btnToggleSpeech, st.sonosSpeech)
    }

    private fun stylePill(tv: TextView, active: Boolean) {
        tv.setBackgroundResource(if (active) R.drawable.bg_pill_active else R.drawable.bg_pill_idle)
        tv.setTextColor(ContextCompat.getColor(this, if (active) R.color.beam_text_primary else R.color.beam_text_secondary))
    }

    private fun requestAddQuickSettingsTile() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            val sbm = getSystemService(StatusBarManager::class.java)
            if (sbm != null) {
                sbm.requestAddTileService(
                    ComponentName(this, BeamQuickTileService::class.java),
                    getString(R.string.tile_label),
                    Icon.createWithResource(this, R.drawable.ic_beam_tile),
                    mainExecutor
                ) { resultCode ->
                    val msg = when (resultCode) {
                        StatusBarManager.TILE_ADD_REQUEST_RESULT_TILE_ADDED -> "Sonos Beam Quick Settings tile added!"
                        StatusBarManager.TILE_ADD_REQUEST_RESULT_TILE_ALREADY_ADDED -> "Sonos Beam tile is already in Quick Settings"
                        else -> "Add 'Sonos Beam' anytime by editing Quick Settings"
                    }
                    Toast.makeText(this, msg, Toast.LENGTH_SHORT).show()
                }
                return
            }
        }
        Toast.makeText(this, "Swipe down Quick Settings → Edit → drag 'Sonos Beam'", Toast.LENGTH_LONG).show()
    }

    private fun requestPinWidget(providerClass: Class<*>, label: String) {
        val mgr = AppWidgetManager.getInstance(this)
        if (mgr != null && mgr.isRequestPinAppWidgetSupported) {
            val ok = mgr.requestPinAppWidget(ComponentName(this, providerClass), null, null)
            if (ok) {
                Toast.makeText(this, "Confirm pinning $label on your home screen", Toast.LENGTH_SHORT).show()
                return
            }
        }
        Toast.makeText(this, "Long-press home screen → Widgets → Beam → $label", Toast.LENGTH_LONG).show()
    }

    private fun showSettingsDialog() {
        val view = LayoutInflater.from(this).inflate(R.layout.dialog_settings, null)
        val edSonos = view.findViewById<EditText>(R.id.edit_sonos_ip)
        val edPref = view.findViewById<EditText>(R.id.edit_preferred_host)
        val edMacLan = view.findViewById<EditText>(R.id.edit_mac_lan)
        val edMacTs = view.findViewById<EditText>(R.id.edit_mac_ts)
        val edWinLan = view.findViewById<EditText>(R.id.edit_win_lan)
        val edWinTs = view.findViewById<EditText>(R.id.edit_win_ts)
        val edToken = view.findViewById<EditText>(R.id.edit_token)
        val cbTokenOverLan = view.findViewById<CheckBox>(R.id.check_token_over_lan)
        val edLinkKey = view.findViewById<EditText>(R.id.edit_link_key)

        edSonos.setText(BeamPrefs.getSonosIp(this))
        edPref.setText(BeamPrefs.getPreferredHost(this))
        edMacLan.setText(BeamPrefs.getMacLanIp(this))
        edMacTs.setText(BeamPrefs.getMacTsIp(this))
        edWinLan.setText(BeamPrefs.getWinLanIp(this))
        edWinTs.setText(BeamPrefs.getWinTsIp(this))
        edToken.setText(BeamPrefs.getControlToken(this))
        cbTokenOverLan.isChecked = BeamPrefs.getTokenOverLan(this)
        edLinkKey.setText(BeamPrefs.getLinkKey(this))

        AlertDialog.Builder(this)
            .setTitle("Beam Host & Network Settings")
            .setView(view)
            .setPositiveButton("Save") { _, _ ->
                BeamPrefs.saveNetworkSettings(
                    ctx = applicationContext,
                    sonosIp = edSonos.text.toString(),
                    preferredHost = edPref.text.toString(),
                    macLan = edMacLan.text.toString(),
                    macTs = edMacTs.text.toString(),
                    winLan = edWinLan.text.toString(),
                    winTs = edWinTs.text.toString(),
                    token = edToken.text.toString(),
                    tokenOverLan = cbTokenOverLan.isChecked,
                    linkKey = edLinkKey.text.toString()
                )
                scope.launch { BeamController.refreshAll(applicationContext) }
            }
            .setNegativeButton("Cancel", null)
            .show()
    }
}
