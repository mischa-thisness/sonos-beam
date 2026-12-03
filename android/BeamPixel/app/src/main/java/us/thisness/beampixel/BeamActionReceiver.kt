package us.thisness.beampixel

import android.app.PendingIntent
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch

/**
 * Handles background widget button clicks (Play/Stop on Beam, Volume +/-, Mute, Optical TV, Night, Speech, Dup, Refresh)
 * without opening an activity or blocking the main thread.
 */
class BeamActionReceiver : BroadcastReceiver() {

    companion object {
        const val ACTION_TOGGLE_STREAM = "us.thisness.beampixel.ACTION_TOGGLE_STREAM"
        const val ACTION_REFRESH = "us.thisness.beampixel.ACTION_REFRESH"
        const val ACTION_VOL_UP = "us.thisness.beampixel.ACTION_VOL_UP"
        const val ACTION_VOL_DOWN = "us.thisness.beampixel.ACTION_VOL_DOWN"
        const val ACTION_TOGGLE_MUTE = "us.thisness.beampixel.ACTION_TOGGLE_MUTE"
        const val ACTION_OPTICAL = "us.thisness.beampixel.ACTION_OPTICAL"
        const val ACTION_TOGGLE_NIGHT = "us.thisness.beampixel.ACTION_TOGGLE_NIGHT"
        const val ACTION_TOGGLE_SPEECH = "us.thisness.beampixel.ACTION_TOGGLE_SPEECH"
        const val ACTION_TOGGLE_DUP = "us.thisness.beampixel.ACTION_TOGGLE_DUP"

        fun pendingAction(ctx: Context, action: String, reqCode: Int): PendingIntent {
            val intent = Intent(ctx, BeamActionReceiver::class.java).apply {
                this.action = action
            }
            return PendingIntent.getBroadcast(
                ctx,
                reqCode,
                intent,
                PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
            )
        }
    }

    override fun onReceive(context: Context, intent: Intent?) {
        val action = intent?.action ?: return
        val appCtx = context.applicationContext
        val pending = goAsync()
        CoroutineScope(Dispatchers.IO).launch {
            try {
                when (action) {
                    ACTION_TOGGLE_STREAM -> {
                        val needsConsent = BeamController.toggleStream(appCtx)
                        if (needsConsent) {
                            // Only a widget built before the switch to Direct UDP gets here: start
                            // the consent screen at once (toggleStream does no I/O in this mode)
                            // and rebuild the widgets so their Play opens it directly next time.
                            appCtx.startActivity(DirectCastConsentActivity.createIntent(appCtx))
                            BeamToggleWidgetProvider.updateAll(appCtx)
                            BeamControlWidgetProvider.updateAll(appCtx)
                        }
                    }
                    ACTION_REFRESH -> BeamController.refreshAll(appCtx)
                    ACTION_VOL_UP -> BeamController.adjustSonosVolume(appCtx, +3)
                    ACTION_VOL_DOWN -> BeamController.adjustSonosVolume(appCtx, -3)
                    ACTION_TOGGLE_MUTE -> BeamController.toggleSonosMute(appCtx)
                    ACTION_OPTICAL -> BeamController.switchSonosOptical(appCtx)
                    ACTION_TOGGLE_NIGHT -> BeamController.toggleSonosNight(appCtx)
                    ACTION_TOGGLE_SPEECH -> BeamController.toggleSonosSpeech(appCtx)
                    ACTION_TOGGLE_DUP -> BeamController.togglePixelDup(appCtx)
                }
            } finally {
                pending.finish()
            }
        }
    }
}
