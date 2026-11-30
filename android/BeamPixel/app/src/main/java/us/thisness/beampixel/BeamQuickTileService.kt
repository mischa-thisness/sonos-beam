package us.thisness.beampixel

import android.app.PendingIntent
import android.content.ComponentName
import android.content.Context
import android.os.Build
import android.service.quicksettings.Tile
import android.service.quicksettings.TileService
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.launch

/**
 * 1-Tap Quick Settings Tile for Android:
 *   - Tap: toggles Pixel audio through Sonos Beam (zero popups in Host Bridge mode; launches consent in Direct UDP mode)
 *   - Long-press: opens Beam Control Center (via QS_TILE_PREFERENCES on MainActivity)
 */
class BeamQuickTileService : TileService() {

    companion object {
        fun requestRefresh(ctx: Context) {
            try {
                requestListeningState(ctx.applicationContext, ComponentName(ctx.applicationContext, BeamQuickTileService::class.java))
            } catch (_: Exception) {
            }
        }
    }

    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)

    override fun onStartListening() {
        super.onStartListening()
        applyStateToTile(BeamController.getCachedState(applicationContext))
        scope.launch {
            val fresh = BeamController.refreshAll(applicationContext)
            applyStateToTile(fresh)
        }
    }

    override fun onClick() {
        super.onClick()
        val appCtx = applicationContext
        val cur = BeamController.getCachedState(appCtx)

        // Optimistic immediate visual feedback while connecting/toggling
        qsTile?.let { tile ->
            tile.state = if (cur.streaming) Tile.STATE_INACTIVE else Tile.STATE_ACTIVE
            tile.subtitle = if (cur.streaming) "Stopping…" else "Connecting…"
            tile.updateTile()
        }

        scope.launch {
            val needsConsent = BeamController.toggleStream(appCtx)
            if (needsConsent) {
                val consentIntent = DirectCastConsentActivity.createIntent(appCtx)
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.UPSIDE_DOWN_CAKE) {
                    val pi = PendingIntent.getActivity(
                        this@BeamQuickTileService,
                        101,
                        consentIntent,
                        PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
                    )
                    startActivityAndCollapse(pi)
                } else {
                    @Suppress("DEPRECATION")
                    startActivityAndCollapse(consentIntent)
                }
            } else {
                applyStateToTile(BeamController.getCachedState(appCtx))
            }
        }
    }

    override fun onDestroy() {
        scope.cancel()
        super.onDestroy()
    }

    private fun applyStateToTile(state: BeamUiState) {
        val tile = qsTile ?: return
        tile.label = getString(R.string.tile_label)
        val hostShort = state.hostName.trim()

        when {
            state.streaming -> {
                tile.state = Tile.STATE_ACTIVE
                tile.subtitle = buildString {
                    append(if (state.directUdpLocal) "UDP" else "Playing")
                    if (hostShort.isNotEmpty()) append(" · $hostShort")
                }
            }
            state.connecting -> {
                tile.state = Tile.STATE_ACTIVE
                tile.subtitle = if (hostShort.isNotEmpty()) "Connecting · $hostShort" else "Connecting…"
            }
            state.lastError.isNotEmpty() -> {
                tile.state = Tile.STATE_INACTIVE
                tile.subtitle = "Host offline"
            }
            else -> {
                tile.state = Tile.STATE_INACTIVE
                tile.subtitle = if (hostShort.isNotEmpty()) "Off · $hostShort" else "Tap to play"
            }
        }
        tile.updateTile()
    }
}
