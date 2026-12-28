package io.github.ababoshin.proxy

import java.io.EOFException
import java.net.Socket
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.CancellationException
import java.util.concurrent.RejectedExecutionException
import java.util.concurrent.ThreadPoolExecutor
import java.util.concurrent.TimeUnit
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean

internal class VncSession(
    private val open: (ConnectionProfile, Int, (AutoCloseable) -> Unit) -> VncTransport =
        { profile, port, register -> SshTunnel.connectVnc(profile, port, register) },
) : AutoCloseable {
    private val closed = AtomicBoolean()
    private val resources = mutableListOf<AutoCloseable>()
    private val input = ThreadPoolExecutor(1, 1, 0, TimeUnit.SECONDS, ArrayBlockingQueue(128))
    @Volatile private var client: RfbClient? = null
    @Volatile private var reportError: ((String) -> Unit)? = null
    val isClosed: Boolean get() = closed.get()

    fun run(profile: ConnectionProfile, remotePort: Int, display: RfbDisplay,
            ready: () -> Unit, failed: (String) -> Unit) {
        var stage = "SSH"
        reportError = failed
        val timer = Executors.newSingleThreadScheduledExecutor()
        val deadline = timer.schedule({
            if (!closed.get()) {
                ConnectionLog.append("VNC: истекло время подключения.")
                failed("Истекло время подключения SSH/VNC. Проверьте сервер и обратный порт.")
                close()
            }
        }, 30, TimeUnit.SECONDS)
        try {
            ConnectionLog.addSecrets(profile)
            ConnectionLog.append("VNC: подключение SSH к профилю «${profile.name}», обратный порт $remotePort; VPN не включается.")
            val tunnel = open(profile, remotePort, ::register)
            register(tunnel)
            checkOpen()
            stage = "VNC"
            RfbClient(tunnel.input, tunnel.output, display).use { rfb ->
                rfb.handshake()
                checkOpen()
                deadline.cancel(false)
                client = rfb
                ConnectionLog.append("VNC: SSH-переадресация и встроенный просмотрщик подключены.")
                ready()
                while (!closed.get()) rfb.readMessage()
            }
        } catch (error: Exception) {
            if (!closed.get()) {
                val message = when {
                    stage == "SSH" -> SshFailure.describe(error)
                    error is RfbException -> error.message ?: "Ошибка протокола VNC."
                    error is EOFException -> "VNC-соединение закрыто. Проверьте, что клиентский ПК подключён и VNC-порт актуален."
                    else -> "Не удалось подключиться к VNC или соединение прервано. Проверьте порт и журнал."
                }
                ConnectionLog.append("VNC: ошибка на этапе $stage (${error.javaClass.simpleName}).")
                failed(message)
            }
        } catch (error: OutOfMemoryError) {
            if (!closed.get()) {
                ConnectionLog.append("VNC: недостаточно памяти для кадра.")
                failed("Недостаточно памяти для экрана VNC. Уменьшите разрешение удалённого экрана.")
            }
        } finally {
            timer.shutdownNow()
            client = null
            close()
        }
    }

    fun send(action: RfbClient.() -> Unit) {
        if (closed.get()) return
        val rfb = client ?: return
        try {
            input.execute {
                if (!closed.get()) {
                    try { rfb.action() }
                    catch (error: Exception) {
                        if (!closed.get()) {
                            ConnectionLog.append("VNC: ошибка отправки ввода (${error.javaClass.simpleName}); соединение закрывается.")
                            reportError?.invoke("Ошибка передачи ввода VNC. Соединение закрывается.")
                            close()
                        }
                    }
                }
            }
        } catch (error: RejectedExecutionException) {
            if (!closed.get()) {
                ConnectionLog.append("VNC: очередь ввода переполнена; соединение закрывается.")
                reportError?.invoke("Ввод VNC перегружен. Подключитесь повторно.")
                close()
            }
        }
    }

    private fun checkOpen() {
        if (closed.get()) throw CancellationException("VNC отключён.")
    }

    private fun register(resource: AutoCloseable) {
        synchronized(resources) {
            if (!closed.get()) {
                if (resources.none { it === resource }) resources.add(resource)
                return
            }
        }
        resource.close()
        checkOpen()
    }

    override fun close() {
        if (!closed.compareAndSet(false, true)) return
        input.shutdownNow()
        val pending = synchronized(resources) { resources.reversed().also { resources.clear() } }
        // Close TCP first so SSH channel shutdown cannot wait on a stalled writer.
        (pending.filterIsInstance<Socket>() + pending.filterNot { it is Socket }).forEach {
            try { it.close() }
            catch (error: Exception) { ConnectionLog.append("VNC: ошибка закрытия ресурса (${error.javaClass.simpleName}).") }
        }
        ConnectionLog.append("VNC отключён; SSH-переадресация закрыта.")
    }
}
