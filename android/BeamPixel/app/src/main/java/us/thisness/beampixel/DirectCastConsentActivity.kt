package us.thisness.beampixel

import android.Manifest
import android.app.Activity
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Bundle
import android.widget.Toast
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.ContextCompat
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch

/**
 * Lightweight transparent activity invoked only in Direct UDP mode to obtain
 * RECORD_AUDIO permission and Android MediaProjection consent before starting DirectUdpAudioService.
 */
class DirectCastConsentActivity : AppCompatActivity() {

    companion object {
        const val EXTRA_TARGET_IP = "target_ip"
        const val EXTRA_TARGET_HOST = "target_host"

        /** Set by the widgets' Play/Stop: toggle Direct UDP (stop it if running, else ask for consent). */
        const val EXTRA_TOGGLE = "toggle"

        fun createIntent(ctx: Context, targetIp: String = "", targetHost: String = ""): Intent =
            Intent(ctx, DirectCastConsentActivity::class.java).apply {
                addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                putExtra(EXTRA_TARGET_IP, targetIp)
                putExtra(EXTRA_TARGET_HOST, targetHost)
            }

        /**
         * Play/Stop for home-screen widgets in Direct UDP mode. A widget click that opens this activity
         * directly is a foreground launch; a broadcast receiver that starts it later (after network
         * I/O) is a background activity start, which Android 10+ may silently block.
         */
        fun togglePendingIntent(ctx: Context, requestCode: Int): PendingIntent =
            PendingIntent.getActivity(
                ctx,
                requestCode,
                createIntent(ctx).putExtra(EXTRA_TOGGLE, true),
                PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
            )

        /** The Play/Stop PendingIntent for the current capture mode. */
        fun streamTogglePendingIntent(ctx: Context, requestCode: Int): PendingIntent =
            if (BeamPrefs.getCaptureMode(ctx) == CaptureMode.DIRECT_UDP) {
                togglePendingIntent(ctx, requestCode)
            } else {
                BeamActionReceiver.pendingAction(ctx, BeamActionReceiver.ACTION_TOGGLE_STREAM, requestCode)
            }
    }

    private var resolvedTargetIp: String = ""
    private var resolvedTargetHost: String = ""

    private val permLauncher = registerForActivityResult(
        ActivityResultContracts.RequestMultiplePermissions()
    ) { grants ->
        val audioOk = grants[Manifest.permission.RECORD_AUDIO] == true ||
            ContextCompat.checkSelfPermission(this, Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED
        if (audioOk) {
            requestProjection()
        } else {
            Toast.makeText(this, "Audio capture permission required for Direct UDP", Toast.LENGTH_SHORT).show()
            finish()
        }
    }

    private val projectionLauncher = registerForActivityResult(
        ActivityResultContracts.StartActivityForResult()
    ) { res ->
        if (res.resultCode == Activity.RESULT_OK && res.data != null) {
            val svcIntent = Intent(this, DirectUdpAudioService::class.java).apply {
                action = DirectUdpAudioService.ACTION_START
                putExtra(DirectUdpAudioService.EXTRA_RESULT_CODE, res.resultCode)
                putExtra(DirectUdpAudioService.EXTRA_RESULT_DATA, res.data)
                putExtra(DirectUdpAudioService.EXTRA_TARGET_IP, resolvedTargetIp)
                putExtra(DirectUdpAudioService.EXTRA_TARGET_HOST, resolvedTargetHost)
            }
            ContextCompat.startForegroundService(this, svcIntent)
            if (BeamPrefs.getRouteToBeamOnStart(applicationContext)) {
                // Switch the Beam to Optical TV only once capture was granted.
                val appCtx = applicationContext
                CoroutineScope(Dispatchers.IO).launch {
                    SonosUpnpClient.switchToOpticalTv(
                        BeamPrefs.getSonosIp(appCtx),
                        BeamController.getCachedState(appCtx).sonosRincon
                    )
                }
            }
        }
        finish()
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        if (intent?.getBooleanExtra(EXTRA_TOGGLE, false) == true) {
            // Widget Play/Stop. The widget may be stale (stream already running, or mode changed).
            val appCtx = applicationContext
            if (DirectUdpAudioService.isRunning.get()) {
                DirectUdpAudioService.stop(appCtx)
                finish()
                return
            }
            if (BeamPrefs.getCaptureMode(appCtx) != CaptureMode.DIRECT_UDP) {
                CoroutineScope(Dispatchers.IO).launch { BeamController.toggleStream(appCtx) }
                finish()
                return
            }
        }
        if (!BeamPrefs.hasUsableLinkKey(applicationContext)) {
            // BeamLink v2: Direct UDP packets are encrypted with the pairing key, so ask for it
            // before Android's capture consent instead of streaming something the desktop drops.
            Toast.makeText(this, "Set the BeamLink pairing key (link_key) in Settings first", Toast.LENGTH_LONG).show()
            finish()
            return
        }
        val passedIp = intent?.getStringExtra(EXTRA_TARGET_IP).orEmpty()
        val passedHost = intent?.getStringExtra(EXTRA_TARGET_HOST).orEmpty()

        if (passedIp.isNotBlank()) {
            resolvedTargetIp = passedIp
            resolvedTargetHost = passedHost.ifBlank { passedIp }
            checkPermissionsAndProceed()
        } else {
            // Auto-discover active BeamLink Primary host first
            CoroutineScope(Dispatchers.Main).launch {
                val host = BeamHostClient.discoverBestHost(applicationContext)
                if (host != null) {
                    resolvedTargetIp = host.ip
                    resolvedTargetHost = host.hostName
                } else {
                    val pref = BeamPrefs.getPreferredHost(applicationContext).lowercase()
                    val macFallback = BeamPrefs.getMacLanIp(applicationContext).ifBlank { BeamPrefs.getMacTsIp(applicationContext) }
                    val winFallback = BeamPrefs.getWinLanIp(applicationContext).ifBlank { BeamPrefs.getWinTsIp(applicationContext) }
                    if (pref == "windows" && winFallback.isNotBlank()) {
                        resolvedTargetIp = winFallback
                        resolvedTargetHost = "Windows"
                    } else if (macFallback.isNotBlank()) {
                        resolvedTargetIp = macFallback
                        resolvedTargetHost = "Mac"
                    } else if (winFallback.isNotBlank()) {
                        resolvedTargetIp = winFallback
                        resolvedTargetHost = "Windows"
                    } else {
                        finish()
                        return@launch
                    }
                }
                checkPermissionsAndProceed()
            }
        }
    }

    private fun checkPermissionsAndProceed() {
        val needed = mutableListOf<String>()
        if (ContextCompat.checkSelfPermission(this, Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED) {
            needed.add(Manifest.permission.RECORD_AUDIO)
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
            ContextCompat.checkSelfPermission(this, Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
        ) {
            needed.add(Manifest.permission.POST_NOTIFICATIONS)
        }
        if (needed.isNotEmpty()) {
            permLauncher.launch(needed.toTypedArray())
        } else {
            requestProjection()
        }
    }

    private fun requestProjection() {
        val mpm = getSystemService(MediaProjectionManager::class.java)
        if (mpm == null) {
            finish()
            return
        }
        projectionLauncher.launch(mpm.createScreenCaptureIntent())
    }
}
