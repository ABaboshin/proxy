package io.github.ababoshin.proxy

import android.Manifest
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Intent
import android.content.pm.PackageManager
import android.net.VpnService
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import libbox.*
import java.net.Socket
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger

class ProxyVpnService : VpnService() {
    companion object {
        @Volatile private var running: ProxyVpnService? = null

        internal fun protectViewerSocket(socket: Socket) {
            running?.let { check(it.protect(socket)) { "Не удалось исключить VNC SSH-соединение из VPN." } }
        }

        const val ACTION_CONNECT = "io.github.ababoshin.proxy.CONNECT"
        const val ACTION_DISCONNECT = "io.github.ababoshin.proxy.DISCONNECT"
        const val EXTRA_PROFILE = "profile"
        private const val SERVICE_CHANNEL = "connection"
        private const val ALERT_CHANNEL = "alerts"
        private const val SERVICE_NOTIFICATION = 1
        private const val ALERT_NOTIFICATION = 2
    }

    private val worker = Executors.newSingleThreadExecutor()
    private val main = Handler(Looper.getMainLooper())
    private val generation = AtomicInteger()
    private var ssh: SshTunnel? = null
    private var platform: AndroidPlatform? = null
    private var server: CommandServer? = null
    private var client: CommandClient? = null
    private var healthCheck: Runnable? = null
    private val notifications by lazy { getSystemService(NotificationManager::class.java) }

    override fun onCreate() {
        super.onCreate()
        running = this
        notifications.createNotificationChannel(NotificationChannel(
            SERVICE_CHANNEL, "Подключение VPN", NotificationManager.IMPORTANCE_LOW
        ))
        notifications.createNotificationChannel(NotificationChannel(
            ALERT_CHANNEL, "Проблемы подключения", NotificationManager.IMPORTANCE_DEFAULT
        ))
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            ACTION_CONNECT -> {
                if (ConnectionStatus.state != ConnectionState.DISCONNECTED) return START_NOT_STICKY
                val profileName = intent.getStringExtra(EXTRA_PROFILE)
                if (profileName.isNullOrBlank()) {
                    ConnectionLog.append("Не указан профиль подключения.")
                    stopSelf(startId)
                    return START_NOT_STICKY
                }
                val token = generation.incrementAndGet()
                ConnectionStatus.error = null
                ConnectionStatus.profileName = profileName
                ConnectionStatus.state = ConnectionState.CONNECTING
                startForeground(SERVICE_NOTIFICATION, foregroundNotification("Подключение…"))
                worker.execute { connect(profileName, token) }
            }
            ACTION_DISCONNECT -> requestDisconnect(false)
            else -> stopSelf(startId)
        }
        return START_NOT_STICKY
    }

    private fun connect(profileName: String, token: Int) {
        var stage = "загрузка профиля"
        try {
            val profile = ProfileRepository(this).load().single { it.name == profileName }
            ConnectionLog.setSecrets(profile)
            ConnectionLog.append("Подключение к профилю «${profile.name}».")
            stage = "подключение SSH"
            val tunnel = SshTunnel.connect(this, profile)
            ssh = tunnel
            ensureCurrent(token)
            stage = "проверка ретранслятора"
            RelayProbe.check(tunnel.localPort, profile.relayUserId, profile.port)
            ensureCurrent(token)

            stage = "запуск маршрутизации"
            Libbox.setup(SetupOptions().apply {
                basePath = filesDir.absolutePath
                workingPath = filesDir.absolutePath
                tempPath = cacheDir.absolutePath
                fixAndroidStack = true
                logMaxLines = 300
            })
            val adapter = AndroidPlatform(this) { alert("Служба VPN сообщает о проблеме. Проверьте журнал.") }
            platform = adapter
            val commandServer = Libbox.newCommandServer(serverHandler, adapter)
            server = commandServer
            commandServer.start()
            commandServer.startOrReloadService(SingBoxConfig.create(profile, tunnel.localPort), OverrideOptions())
            ensureCurrent(token)
            val options = CommandClientOptions().apply {
                addCommand(Libbox.CommandLog)
                addCommand(Libbox.CommandStatus)
                statusInterval = TimeUnit.SECONDS.toNanos(5)
            }
            val commandClient = Libbox.newCommandClient(clientHandler(token), options)
            client = commandClient
            commandClient.connect()
            ensureCurrent(token)
            main.post {
                if (generation.get() == token) {
                    ConnectionStatus.state = ConnectionState.CONNECTED
                    ConnectionLog.append("VPN подключён.")
                    notifications.notify(SERVICE_NOTIFICATION, foregroundNotification("Подключено: ${profile.name}"))
                    startHealthCheck(token)
                }
            }
        } catch (error: Exception) {
            cleanup()
            if (generation.get() == token) {
                val message = "Не удалось подключиться. Проверьте профиль и журнал."
                ConnectionLog.append("Ошибка подключения: $stage (${error.javaClass.simpleName}).")
                if (stage == "подключение SSH") ConnectionLog.append(SshFailure.describe(error))
                main.post {
                    if (generation.get() == token) {
                        ConnectionStatus.error = message
                        ConnectionStatus.state = ConnectionState.DISCONNECTED
                        alert(message)
                        stopForeground(STOP_FOREGROUND_REMOVE)
                        stopSelf()
                    }
                }
            }
        }
    }

    private fun ensureCurrent(token: Int) {
        check(generation.get() == token) { "Подключение отменено." }
    }

    private fun startHealthCheck(token: Int) {
        val check = object : Runnable {
            override fun run() {
                if (generation.get() != token || ConnectionStatus.state != ConnectionState.CONNECTED) return
                if (ssh?.isConnected != true) {
                    ConnectionLog.append("SSH-соединение прервано.")
                    requestDisconnect(true)
                } else {
                    main.postDelayed(this, 5000)
                }
            }
        }
        healthCheck = check
        main.postDelayed(check, 5000)
    }

    private fun requestDisconnect(unexpected: Boolean) {
        if (ConnectionStatus.state == ConnectionState.DISCONNECTED ||
            ConnectionStatus.state == ConnectionState.DISCONNECTING) return
        generation.incrementAndGet()
        ConnectionStatus.state = ConnectionState.DISCONNECTING
        healthCheck?.let(main::removeCallbacks)
        healthCheck = null
        worker.execute {
            cleanup()
            main.post {
                ConnectionStatus.state = ConnectionState.DISCONNECTED
                ConnectionStatus.profileName = null
                val message = if (unexpected) "Соединение прервано. VPN отключён." else "VPN отключён."
                ConnectionStatus.error = if (unexpected) message else null
                ConnectionLog.append(message)
                if (unexpected) alert(message)
                stopForeground(STOP_FOREGROUND_REMOVE)
                stopSelf()
            }
        }
    }

    private fun cleanup() {
        fun close(name: String, operation: () -> Unit) {
            try { operation() } catch (error: Exception) {
                ConnectionLog.append("Ошибка закрытия $name (${error.javaClass.simpleName}).")
            }
        }
        client?.let { close("журнала", it::disconnect) }
        client = null
        server?.let {
            close("маршрутизации", it::closeService)
            close("службы маршрутизации", it::close)
        }
        server = null
        platform?.let { close("VPN-интерфейса", it::close) }
        platform = null
        ssh?.let { close("SSH", it::close) }
        ssh = null
    }

    override fun onRevoke() {
        ConnectionLog.append("Разрешение VPN отозвано системой.")
        requestDisconnect(true)
        super.onRevoke()
    }

    override fun onDestroy() {
        if (running === this) running = null
        generation.incrementAndGet()
        healthCheck?.let(main::removeCallbacks)
        worker.execute { cleanup() }
        worker.shutdown()
        ConnectionStatus.state = ConnectionState.DISCONNECTED
        ConnectionStatus.profileName = null
        super.onDestroy()
    }

    private fun foregroundNotification(text: String): Notification {
        val open = PendingIntent.getActivity(this, 0, Intent(this, MainActivity::class.java),
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)
        val disconnect = PendingIntent.getService(this, 0,
            Intent(this, ProxyVpnService::class.java).setAction(ACTION_DISCONNECT),
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)
        return Notification.Builder(this, SERVICE_CHANNEL)
            .setSmallIcon(R.drawable.ic_proxy_notification)
            .setContentTitle("Proxy")
            .setContentText(text)
            .setContentIntent(open)
            .setOngoing(true)
            .addAction(Notification.Action.Builder(null, "Отключить", disconnect).build())
            .build()
    }

    private fun alert(text: String) {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
            checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED) {
            ConnectionLog.append("Уведомление не показано: разрешение отключено.")
            return
        }
        val open = PendingIntent.getActivity(this, 0, Intent(this, MainActivity::class.java),
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE)
        notifications.notify(ALERT_NOTIFICATION, Notification.Builder(this, ALERT_CHANNEL)
            .setSmallIcon(R.drawable.ic_proxy_notification)
            .setContentTitle("Proxy")
            .setContentText(text)
            .setStyle(Notification.BigTextStyle().bigText(text))
            .setContentIntent(open)
            .setAutoCancel(true)
            .build())
    }

    private val serverHandler = object : CommandServerHandler {
        override fun serviceStop() { main.post { requestDisconnect(false) } }
        override fun serviceReload() = throw UnsupportedOperationException("Перезагрузка не поддерживается.")
        override fun getSystemProxyStatus() = SystemProxyStatus().apply { available = false; enabled = false }
        override fun setSystemProxyEnabled(enabled: Boolean) = throw UnsupportedOperationException("Прокси не поддерживается.")
        override fun triggerNativeCrash() = throw UnsupportedOperationException("Операция не поддерживается.")
        override fun connectSSHAgent(): Int = throw UnsupportedOperationException("SSH-агент не поддерживается.")
        override fun writeDebugMessage(message: String) { ConnectionLog.append(message) }
    }

    private fun clientHandler(token: Int) = object : CommandClientHandler {
        private var monitor = ThroughputMonitor()
        private var lastTime = 0L
        private var lastBytes = 0L
        private var warned = false

        override fun connected() {
            monitor = ThroughputMonitor()
            lastTime = 0L
            lastBytes = 0L
            warned = false
        }
        override fun disconnected(message: String) {
            if (generation.get() != token) return
            ConnectionLog.append("Журнал маршрутизации недоступен.")
            main.post {
                if (generation.get() == token &&
                    (ConnectionStatus.state == ConnectionState.CONNECTING ||
                        ConnectionStatus.state == ConnectionState.CONNECTED)) requestDisconnect(true)
            }
        }
        override fun writeLogs(messageList: LogIterator) {
            while (messageList.hasNext()) {
                val message = messageList.next().message
                if (generation.get() == token) ConnectionLog.append(message)
            }
        }
        override fun writeStatus(message: StatusMessage) {
            if (generation.get() != token || !message.trafficAvailable) return
            val now = SystemClock.elapsedRealtime()
            val bytes = message.uplinkTotal + message.downlinkTotal
            val seconds = (now - lastTime) / 1000.0
            if (lastTime != 0L && seconds > 0 && seconds <= 30 && bytes >= lastBytes) {
                val state = monitor.observe(bytes - lastBytes, seconds)
                if (state == ThroughputState.POSSIBLY_SLOW && !warned) {
                    warned = true
                    ConnectionLog.append("Скорость соединения необычно низкая.")
                    alert("Скорость соединения необычно низкая. Возможно замедление сети.")
                } else if (state == ThroughputState.NORMAL || state == ThroughputState.IDLE) {
                    warned = false
                }
            }
            lastTime = now
            lastBytes = bytes
        }
        override fun clearLogs() = Unit
        override fun setDefaultLogLevel(level: Int) = Unit
        override fun writeGroups(message: OutboundGroupIterator) = Unit
        override fun writeOutbounds(message: OutboundGroupItemIterator) = Unit
        override fun initializeClashMode(modeList: StringIterator, currentMode: String) = Unit
        override fun updateClashMode(newMode: String) = Unit
        override fun writeConnectionEvents(events: ConnectionEvents) = Unit
    }
}
