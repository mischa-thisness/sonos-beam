package us.thisness.beampixel

import android.Manifest
import android.app.Activity
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.content.pm.ServiceInfo
import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioPlaybackCaptureConfiguration
import android.media.AudioRecord
import android.media.projection.MediaProjection
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.IBinder
import android.os.Process
import androidx.core.app.NotificationCompat
import androidx.core.content.ContextCompat
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Direct BeamLink UDP Capture Service (Fallback when Wireless ADB is unavailable).
 *
 * Uses Android's MediaProjection + AudioPlaybackCaptureConfiguration to capture 48 kHz
 * 16-bit stereo PCM directly on the device and stream 4 ms (192-frame) BLNK UDP packets
 * with flags=1 to the active BeamLink Primary host (Mac or Windows) on UDP :18422.
 * Every packet is AES-256-GCM sealed with the BeamLink pairing key (BeamLink v2); without a
 * key the service does not start.
 */
class DirectUdpAudioService : Service() {

    companion object {
        const val ACTION_START = "us.thisness.beampixel.DIRECT_UDP_START"
        const val ACTION_STOP = "us.thisness.beampixel.DIRECT_UDP_STOP"
        const val EXTRA_RESULT_CODE = "result_code"
        const val EXTRA_RESULT_DATA = "result_data"
        const val EXTRA_TARGET_IP = "target_ip"
        const val EXTRA_TARGET_HOST = "target_host"

        private const val CHANNEL_ID = "beam_direct_udp"
        private const val NOTIF_ID = 18422

        val isRunning = AtomicBoolean(false)
        @Volatile
        var activeTargetIp: String = ""
            private set
        @Volatile
        var activeTargetHost: String = ""
            private set

        fun stop(ctx: Context) {
            if (!isRunning.get()) return
            val i = Intent(ctx, DirectUdpAudioService::class.java).apply { action = ACTION_STOP }
            ctx.startService(i)
        }
    }

    private var mediaProjection: MediaProjection? = null
    private var audioRecord: AudioRecord? = null
    private var udpSocket: DatagramSocket? = null
    private var workerThread: Thread? = null
    private val stopping = AtomicBoolean(false)

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_STOP -> {
                stopCaptureAndSelf()
                return START_NOT_STICKY
            }
            ACTION_START -> {
                val resultCode = intent.getIntExtra(EXTRA_RESULT_CODE, Activity.RESULT_CANCELED)
                val resultData: Intent? = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                    intent.getParcelableExtra(EXTRA_RESULT_DATA, Intent::class.java)
                } else {
                    @Suppress("DEPRECATION")
                    intent.getParcelableExtra(EXTRA_RESULT_DATA)
                }
                val targetIp = intent.getStringExtra(EXTRA_TARGET_IP).orEmpty()
                val targetHost = intent.getStringExtra(EXTRA_TARGET_HOST).orEmpty().ifBlank { targetIp }

                if (resultCode != Activity.RESULT_OK || resultData == null || targetIp.isBlank()) {
                    stopSelf()
                    return START_NOT_STICKY
                }
                if (ContextCompat.checkSelfPermission(this, Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED) {
                    stopSelf()
                    return START_NOT_STICKY
                }
                val linkKey = BeamLinkUdpPacket.deriveKey(BeamPrefs.getLinkKey(this))
                if (linkKey == null) {
                    stopSelf()
                    return START_NOT_STICKY
                }

                startCapture(resultCode, resultData, targetIp, targetHost, linkKey)
                return START_STICKY
            }
            else -> {
                stopSelf()
                return START_NOT_STICKY
            }
        }
    }

    private fun ensureNotificationChannel() {
        val nm = getSystemService(NotificationManager::class.java) ?: return
        val ch = NotificationChannel(
            CHANNEL_ID,
            getString(R.string.notif_channel_name),
            NotificationManager.IMPORTANCE_LOW
        ).apply {
            description = getString(R.string.notif_channel_desc)
            setShowBadge(false)
        }
        nm.createNotificationChannel(ch)
    }

    private fun buildNotification(targetHost: String): Notification {
        ensureNotificationChannel()
        val openIntent = PendingIntent.getActivity(
            this,
            10,
            Intent(this, MainActivity::class.java),
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )
        val stopIntent = PendingIntent.getService(
            this,
            11,
            Intent(this, DirectUdpAudioService::class.java).apply { action = ACTION_STOP },
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )
        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_beam_tile)
            .setContentTitle("Streaming to Sonos Beam")
            .setContentText("48 kHz Direct UDP → $targetHost")
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .setContentIntent(openIntent)
            .addAction(0, "Stop", stopIntent)
            .build()
    }

    private fun startCapture(resultCode: Int, resultData: Intent, targetIp: String, targetHost: String, linkKey: ByteArray) {
        tearDownResources()
        stopping.set(false)

        // Android 14+ requires startForeground(FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION) BEFORE getMediaProjection()
        val notif = buildNotification(targetHost)
        startForeground(NOTIF_ID, notif, ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION)

        try {
            val mpm = getSystemService(MediaProjectionManager::class.java)
            val projection = mpm?.getMediaProjection(resultCode, resultData)
            if (projection == null) {
                stopCaptureAndSelf()
                return
            }
            projection.registerCallback(object : MediaProjection.Callback() {
                override fun onStop() {
                    stopCaptureAndSelf()
                }
            }, null)
            mediaProjection = projection

            val captureConfig = AudioPlaybackCaptureConfiguration.Builder(projection)
                .addMatchingUsage(AudioAttributes.USAGE_MEDIA)
                .addMatchingUsage(AudioAttributes.USAGE_GAME)
                .addMatchingUsage(AudioAttributes.USAGE_UNKNOWN)
                .build()

            val format = AudioFormat.Builder()
                .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                .setSampleRate(BeamLinkUdpPacket.SAMPLE_RATE)
                .setChannelMask(AudioFormat.CHANNEL_IN_STEREO)
                .build()

            val minBuf = AudioRecord.getMinBufferSize(
                BeamLinkUdpPacket.SAMPLE_RATE,
                AudioFormat.CHANNEL_IN_STEREO,
                AudioFormat.ENCODING_PCM_16BIT
            ).coerceAtLeast(BeamLinkUdpPacket.PAYLOAD_BYTES * 4)

            val recorder = AudioRecord.Builder()
                .setAudioFormat(format)
                .setBufferSizeInBytes(minBuf)
                .setAudioPlaybackCaptureConfig(captureConfig)
                .build()

            if (recorder.state != AudioRecord.STATE_INITIALIZED) {
                recorder.release()
                stopCaptureAndSelf()
                return
            }

            val sock = DatagramSocket()
            val targetAddr = InetAddress.getByName(targetIp)
            audioRecord = recorder
            udpSocket = sock
            activeTargetIp = targetIp
            activeTargetHost = targetHost
            isRunning.set(true)

            BeamController.onDirectUdpStateChanged(applicationContext, running = true, hostName = targetHost, hostIp = targetIp)

            val sealer = BeamLinkUdpPacket.Sealer(linkKey)
            recorder.startRecording()
            workerThread = Thread({
                Process.setThreadPriority(Process.THREAD_PRIORITY_URGENT_AUDIO)
                streamLoop(recorder, sock, targetAddr, sealer)
            }, "BeamPixelDirectUdp").apply {
                isDaemon = true
                start()
            }
        } catch (_: Exception) {
            stopCaptureAndSelf()
        }
    }

    private fun streamLoop(recorder: AudioRecord, sock: DatagramSocket, targetAddr: InetAddress, sealer: BeamLinkUdpPacket.Sealer) {
        val pcmBuf = ByteArray(BeamLinkUdpPacket.PAYLOAD_BYTES)
        val packetBuf = ByteArray(BeamLinkUdpPacket.TOTAL_BYTES)
        val dp = DatagramPacket(packetBuf, packetBuf.size, targetAddr, BeamLinkUdpPacket.AUDIO_PORT)
        var silentFrames = 0
        val silenceCutoffFrames = BeamLinkUdpPacket.SAMPLE_RATE * 3 / 2 // 1.5s silence gate (matches Mac/Win Client)

        while (!stopping.get() && isRunning.get()) {
            var filled = 0
            while (filled < BeamLinkUdpPacket.PAYLOAD_BYTES && !stopping.get()) {
                val n = recorder.read(
                    pcmBuf,
                    filled,
                    BeamLinkUdpPacket.PAYLOAD_BYTES - filled
                )
                if (n <= 0) break
                filled += n
            }
            if (filled < BeamLinkUdpPacket.PAYLOAD_BYTES || stopping.get()) break

            val active = BeamLinkUdpPacket.hasAudioActivity(
                pcmBuf,
                0,
                BeamLinkUdpPacket.PAYLOAD_BYTES
            )
            if (active) {
                silentFrames = 0
            } else {
                silentFrames += BeamLinkUdpPacket.PACKET_FRAMES
                if (silentFrames > silenceCutoffFrames) {
                    // Let host receiver sleep at 0% CPU while Pixel is silent
                    continue
                }
            }

            try {
                val len = sealer.seal(
                    pcm = pcmBuf,
                    pcmOffset = 0,
                    payloadLength = BeamLinkUdpPacket.PAYLOAD_BYTES,
                    dst = packetBuf,
                    frames = BeamLinkUdpPacket.PACKET_FRAMES,
                    flags = BeamLinkUdpPacket.FLAG_PIXEL_DIRECT
                )
                dp.setData(packetBuf, 0, len)
                sock.send(dp)
            } catch (_: Exception) {
                if (stopping.get()) break
            }
        }
    }

    private fun tearDownResources() {
        stopping.set(true)
        isRunning.set(false)
        try { audioRecord?.stop() } catch (_: Exception) {}
        try { audioRecord?.release() } catch (_: Exception) {}
        audioRecord = null
        try { udpSocket?.close() } catch (_: Exception) {}
        udpSocket = null
        try { workerThread?.join(400) } catch (_: Exception) {}
        workerThread = null
        try { mediaProjection?.stop() } catch (_: Exception) {}
        mediaProjection = null
    }

    private fun stopCaptureAndSelf() {
        val wasRunning = isRunning.getAndSet(false)
        tearDownResources()
        activeTargetIp = ""
        activeTargetHost = ""
        if (wasRunning) {
            BeamController.onDirectUdpStateChanged(applicationContext, running = false, hostName = "", hostIp = "")
        }
        stopForeground(STOP_FOREGROUND_REMOVE)
        stopSelf()
    }

    override fun onDestroy() {
        val wasRunning = isRunning.getAndSet(false)
        tearDownResources()
        activeTargetIp = ""
        activeTargetHost = ""
        if (wasRunning) {
            BeamController.onDirectUdpStateChanged(applicationContext, running = false, hostName = "", hostIp = "")
        }
        super.onDestroy()
    }
}
