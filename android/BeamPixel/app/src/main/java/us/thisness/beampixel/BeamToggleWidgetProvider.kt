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
 * Compact 2x1 Home Screen Toggle Pill Widget ("Sonos Beam Toggle").
 * Tap anywhere on the pill to toggle Pixel audio through Sonos Beam; tap the soundbar icon to open the app.
 */
class BeamToggleWidgetProvider : AppWidgetProvider() {

    companion object {
        fun updateAll(ctx: Context, state: BeamUiState = BeamController.getCachedState(ctx)) {
            val mgr = AppWidgetManager.getInstance(ctx) ?: return
            val ids = mgr.getAppWidgetIds(ComponentName(ctx, BeamToggleWidgetProvider::class.java))
            if (ids.isEmpty()) return
            val views = buildViews(ctx, state)
            for (id in ids) {
                mgr.updateAppWidget(id, views)
            }
        }

        private fun buildViews(ctx: Context, state: BeamUiState): RemoteViews {
            val views = RemoteViews(ctx.packageName, R.layout.widget_beam_toggle)

            val rootBg = if (state.streaming || state.connecting) R.drawable.bg_widget_active else R.drawable.bg_widget_surface
            views.setInt(R.id.widget_toggle_root, "setBackgroundResource", rootBg)

            val dotRes = when {
                state.streaming -> R.drawable.dot_green
                state.connecting -> R.drawable.dot_cyan
                state.lastError.isNotEmpty() -> R.drawable.dot_orange
                else -> R.drawable.dot_gray
            }
            views.setImageViewResource(R.id.widget_toggle_dot, dotRes)

            val hostShort = state.hostName.trim()

            val subtitle = when {
                state.streaming -> buildString {
                    append(if (state.directUdpLocal) "Direct UDP" else state.transport)
                    if (hostShort.isNotEmpty()) append(" · $hostShort")
                }
                state.connecting -> "Connecting…"
                state.lastError.isNotEmpty() -> "Host offline"
                else -> if (hostShort.isNotEmpty()) "Standby · $hostShort" else "Tap to play"
            }
            views.setTextViewText(R.id.widget_toggle_title, "Sonos ${state.sonosRoom}")
            views.setTextViewText(R.id.widget_toggle_subtitle, subtitle)

            val badgeText = when {
                state.streaming -> "Stop"
                state.connecting -> "…"
                else -> "Play"
            }
            val badgeBg = if (state.streaming) R.drawable.bg_pill_danger else R.drawable.bg_pill_green
            val badgeColor = ContextCompat.getColor(ctx, if (state.streaming) R.color.beam_danger else R.color.beam_green)
            views.setTextViewText(R.id.widget_toggle_badge, badgeText)
            views.setInt(R.id.widget_toggle_badge, "setBackgroundResource", badgeBg)
            views.setTextColor(R.id.widget_toggle_badge, badgeColor)

            // Root & badge tap -> 1-tap toggle Pixel -> Sonos Beam (opens the consent screen directly in Direct UDP mode)
            val togglePi = DirectCastConsentActivity.streamTogglePendingIntent(ctx, 201)
            views.setOnClickPendingIntent(R.id.widget_toggle_root, togglePi)
            views.setOnClickPendingIntent(R.id.widget_toggle_badge, togglePi)

            // Icon tap -> open Control Center
            val openPi = PendingIntent.getActivity(
                ctx,
                202,
                Intent(ctx, MainActivity::class.java),
                PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
            )
            views.setOnClickPendingIntent(R.id.widget_toggle_icon, openPi)

            return views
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
