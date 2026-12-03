package us.thisness.beampixel

import android.app.PendingIntent
import android.appwidget.AppWidgetManager
import android.appwidget.AppWidgetProvider
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.widget.RemoteViews
import androidx.core.content.ContextCompat
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch

/**
 * Full 4x2 Home Screen Control Widget ("Sonos Beam Controls"):
 *   - 1-tap "Play on Beam" / "Stop" toggle for Pixel audio
 *   - Direct Sonos Beam Volume (-3% / Vol% / +3%) + Mute + Optical TV
 *   - Quick toggles: Night Sound, Speech Enhancement, +Phone Speaker (Dup), Open App
 */
class BeamControlWidgetProvider : AppWidgetProvider() {

    companion object {
        fun updateAll(ctx: Context, state: BeamUiState = BeamController.getCachedState(ctx)) {
            val mgr = AppWidgetManager.getInstance(ctx) ?: return
            val ids = mgr.getAppWidgetIds(ComponentName(ctx, BeamControlWidgetProvider::class.java))
            if (ids.isEmpty()) return
            val views = buildViews(ctx, state)
            for (id in ids) {
                mgr.updateAppWidget(id, views)
            }
        }

        private fun buildViews(ctx: Context, state: BeamUiState): RemoteViews {
            val views = RemoteViews(ctx.packageName, R.layout.widget_beam_control)

            val rootBg = if (state.streaming) R.drawable.bg_widget_active else R.drawable.bg_widget_surface
            views.setInt(R.id.widget_ctrl_root, "setBackgroundResource", rootBg)

            val dotRes = when {
                state.streaming -> R.drawable.dot_green
                state.connecting -> R.drawable.dot_cyan
                state.sonosOnline -> R.drawable.dot_green
                else -> R.drawable.dot_orange
            }
            views.setImageViewResource(R.id.widget_ctrl_dot, dotRes)

            views.setTextViewText(R.id.widget_ctrl_title, "Sonos ${state.sonosRoom}")

            val hostShort = state.hostName.trim()
            val sub = when {
                state.streaming -> "Streaming · ${if (state.directUdpLocal) "Direct UDP" else state.transport}${if (hostShort.isNotEmpty()) " ($hostShort)" else ""}"
                state.connecting -> "Connecting Pixel…"
                state.sonosOnline -> "${state.sonosAudioIn}${if (hostShort.isNotEmpty()) " · $hostShort ready" else ""}"
                else -> state.statusDetail
            }
            views.setTextViewText(R.id.widget_ctrl_subtitle, sub)

            // Play / Stop Button
            val streamText = when {
                state.streaming -> "■ Stop"
                state.connecting -> "Connecting…"
                else -> "▶ Play on Beam"
            }
            views.setTextViewText(R.id.widget_ctrl_stream_btn, streamText)
            views.setInt(
                R.id.widget_ctrl_stream_btn,
                "setBackgroundResource",
                if (state.streaming) R.drawable.bg_pill_danger else R.drawable.bg_pill_green
            )
            views.setTextColor(
                R.id.widget_ctrl_stream_btn,
                ContextCompat.getColor(ctx, if (state.streaming) R.color.beam_danger else R.color.beam_green)
            )

            // Volume & Mute
            val volLabel = when {
                !state.sonosOnline -> "Offline"
                state.sonosMuted -> "Muted"
                else -> "Vol ${state.sonosVolume}%"
            }
            views.setTextViewText(R.id.widget_ctrl_vol_label, volLabel)
            views.setInt(
                R.id.widget_ctrl_mute,
                "setBackgroundResource",
                if (state.sonosMuted) R.drawable.bg_pill_danger else R.drawable.bg_pill_idle
            )
            views.setTextColor(
                R.id.widget_ctrl_mute,
                ContextCompat.getColor(ctx, if (state.sonosMuted) R.color.beam_danger else R.color.beam_text_primary)
            )

            // Optical TV pill
            views.setInt(
                R.id.widget_ctrl_optical,
                "setBackgroundResource",
                if (state.sonosOnline && state.sonosIsTv) R.drawable.bg_pill_active else R.drawable.bg_pill_idle
            )

            // Night / Speech / Dup pills
            styleTogglePill(ctx, views, R.id.widget_ctrl_night, state.sonosNight)
            styleTogglePill(ctx, views, R.id.widget_ctrl_speech, state.sonosSpeech)
            styleTogglePill(ctx, views, R.id.widget_ctrl_dup, state.duplicateOnPixel)

            // Wire PendingIntents
            val openPi = PendingIntent.getActivity(
                ctx,
                300,
                Intent(ctx, MainActivity::class.java),
                PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
            )
            views.setOnClickPendingIntent(R.id.widget_ctrl_header, openPi)
            views.setOnClickPendingIntent(R.id.widget_ctrl_open, openPi)
            views.setOnClickPendingIntent(R.id.widget_ctrl_vol_label, openPi)

            // Opens the consent screen directly in Direct UDP mode (no background activity start).
            views.setOnClickPendingIntent(
                R.id.widget_ctrl_stream_btn,
                DirectCastConsentActivity.streamTogglePendingIntent(ctx, 301)
            )
            views.setOnClickPendingIntent(
                R.id.widget_ctrl_refresh,
                BeamActionReceiver.pendingAction(ctx, BeamActionReceiver.ACTION_REFRESH, 302)
            )
            views.setOnClickPendingIntent(
                R.id.widget_ctrl_mute,
                BeamActionReceiver.pendingAction(ctx, BeamActionReceiver.ACTION_TOGGLE_MUTE, 303)
            )
            views.setOnClickPendingIntent(
                R.id.widget_ctrl_vol_down,
                BeamActionReceiver.pendingAction(ctx, BeamActionReceiver.ACTION_VOL_DOWN, 304)
            )
            views.setOnClickPendingIntent(
                R.id.widget_ctrl_vol_up,
                BeamActionReceiver.pendingAction(ctx, BeamActionReceiver.ACTION_VOL_UP, 305)
            )
            views.setOnClickPendingIntent(
                R.id.widget_ctrl_optical,
                BeamActionReceiver.pendingAction(ctx, BeamActionReceiver.ACTION_OPTICAL, 306)
            )
            views.setOnClickPendingIntent(
                R.id.widget_ctrl_night,
                BeamActionReceiver.pendingAction(ctx, BeamActionReceiver.ACTION_TOGGLE_NIGHT, 307)
            )
            views.setOnClickPendingIntent(
                R.id.widget_ctrl_speech,
                BeamActionReceiver.pendingAction(ctx, BeamActionReceiver.ACTION_TOGGLE_SPEECH, 308)
            )
            views.setOnClickPendingIntent(
                R.id.widget_ctrl_dup,
                BeamActionReceiver.pendingAction(ctx, BeamActionReceiver.ACTION_TOGGLE_DUP, 309)
            )

            return views
        }

        private fun styleTogglePill(ctx: Context, views: RemoteViews, viewId: Int, active: Boolean) {
            views.setInt(viewId, "setBackgroundResource", if (active) R.drawable.bg_pill_active else R.drawable.bg_pill_idle)
            views.setTextColor(
                viewId,
                ContextCompat.getColor(ctx, if (active) R.color.beam_text_primary else R.color.beam_text_secondary)
            )
        }
    }

    override fun onUpdate(context: Context, appWidgetManager: AppWidgetManager, appWidgetIds: IntArray) {
        updateAll(context)
        val pending = goAsync()
        CoroutineScope(Dispatchers.IO).launch {
            try {
                BeamController.refreshAll(context.applicationContext)
            } finally {
                pending.finish()
            }
        }
    }
}
