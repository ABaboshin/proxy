package io.github.ababoshin.proxy

import android.net.VpnService
import com.jcraft.jsch.HostKey
import com.jcraft.jsch.HostKeyRepository
import com.jcraft.jsch.JSch
import com.jcraft.jsch.Session
import com.jcraft.jsch.SocketFactory
import com.jcraft.jsch.UserInfo
import java.io.InputStream
import java.io.OutputStream
import java.net.InetSocketAddress
import java.net.Socket
import java.net.ConnectException
import java.net.SocketTimeoutException
import java.net.UnknownHostException
import java.security.MessageDigest

internal class SshTunnel private constructor(
    private val session: Session,
    val localPort: Int,
) : AutoCloseable {
    val isConnected: Boolean get() = session.isConnected

    override fun close() {
        session.disconnect()
    }

    companion object {
        fun connect(service: VpnService, profile: ConnectionProfile): SshTunnel {
            profile.validate()
            val expected = requireNotNull(ConnectionProfile.fingerprintBytes(profile.hostKeyFingerprint))
            val ssh = JSch()
            ssh.hostKeyRepository = FingerprintRepository(expected)
            if (profile.authentication == "PrivateKey") {
                val key = requireNotNull(profile.privateKey).toByteArray(Charsets.UTF_8)
                val passphrase = profile.passphrase?.toByteArray(Charsets.UTF_8)
                try {
                    ssh.addIdentity("profile", key, null, passphrase)
                } finally {
                    key.fill(0)
                    passphrase?.fill(0)
                }
            }
            val session = ssh.getSession(profile.username, profile.host, profile.port)
            session.setConfig("StrictHostKeyChecking", "yes")
            session.setSocketFactory(ProtectedSocketFactory(service))
            if (profile.authentication == "Password") session.setPassword(profile.password)
            session.setServerAliveInterval(15000)
            session.setServerAliveCountMax(3)
            try {
                session.connect(15000)
                val localPort = session.setPortForwardingL("127.0.0.1", 0, "127.0.0.1", profile.relayPort)
                return SshTunnel(session, localPort)
            } catch (error: Exception) {
                session.disconnect()
                throw error
            }
        }
    }
}

internal class FingerprintRepository(private val expected: ByteArray) : HostKeyRepository {
    override fun check(host: String?, key: ByteArray?): Int =
        if (key != null && MessageDigest.isEqual(expected, MessageDigest.getInstance("SHA-256").digest(key))) {
            HostKeyRepository.OK
        } else {
            HostKeyRepository.CHANGED
        }

    override fun add(hostkey: HostKey?, ui: UserInfo?) = throw UnsupportedOperationException()
    override fun remove(host: String?, type: String?) = throw UnsupportedOperationException()
    override fun remove(host: String?, type: String?, key: ByteArray?) = throw UnsupportedOperationException()
    override fun getKnownHostsRepositoryID(): String = "SHA256"
    override fun getHostKey(): Array<HostKey> = emptyArray()
    override fun getHostKey(host: String?, type: String?): Array<HostKey> = emptyArray()
}

internal object SshFailure {
    fun describe(error: Exception): String {
        val causes = generateSequence<Throwable>(error) { it.cause }.take(10).toList()
        if (causes.any { it is SocketTimeoutException }) return "Истекло время ожидания SSH-сервера."
        if (causes.any { it is UnknownHostException }) return "Не удалось определить адрес SSH-сервера."
        if (causes.any { it is ConnectException }) return "Не удалось установить TCP-соединение с SSH-сервером."
        val messages = causes.map { it.message.orEmpty().lowercase(java.util.Locale.ROOT) }
        return when {
            messages.any { it.contains("hostkey has been changed") || it.contains("reject hostkey") } ->
                "Отпечаток ключа SSH-сервера не совпадает с профилем."
            messages.any { it.contains("algorithm negotiation fail") } ->
                "Не удалось согласовать криптографические алгоритмы SSH."
            messages.any { it.startsWith("auth fail") || it.startsWith("auth cancel") } ->
                "SSH-сервер отклонил вход. Проверьте имя пользователя и пароль или ключ."
            messages.any { it.contains("invalid privatekey") } ->
                "Не удалось прочитать закрытый SSH-ключ. Проверьте формат и пароль ключа."
            else -> "SSH-соединение завершилось с ошибкой. Проверьте доступность сервера и параметры профиля."
        }
    }
}

private class ProtectedSocketFactory(private val service: VpnService) : SocketFactory {
    override fun createSocket(host: String, port: Int): Socket {
        val socket = Socket()
        try {
            socket.bind(InetSocketAddress(0))
            check(service.protect(socket)) { "Не удалось исключить SSH-соединение из VPN." }
            socket.connect(InetSocketAddress(host, port), 15000)
            return socket
        } catch (error: Exception) {
            socket.close()
            throw error
        }
    }

    override fun getInputStream(socket: Socket): InputStream = socket.getInputStream()
    override fun getOutputStream(socket: Socket): OutputStream = socket.getOutputStream()
}
