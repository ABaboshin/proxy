package io.github.ababoshin.proxy

import java.time.OffsetDateTime
import java.util.ArrayDeque

internal enum class ConnectionState { DISCONNECTED, CONNECTING, CONNECTED, DISCONNECTING }

internal object ConnectionStatus {
    @Volatile var state = ConnectionState.DISCONNECTED
    @Volatile var profileName: String? = null
    @Volatile var error: String? = null
}

internal object ConnectionLog {
    private val lines = ArrayDeque<String>()
    private var secrets: List<String> = emptyList()

    @Synchronized
    fun setSecrets(profile: ConnectionProfile) {
        secrets = listOfNotNull(profile.password, profile.privateKey, profile.passphrase, profile.relayUserId.toString())
            .filter { it.isNotEmpty() }
    }

    @Synchronized
    fun addSecrets(profile: ConnectionProfile) {
        secrets = (secrets + listOfNotNull(profile.password, profile.privateKey, profile.passphrase,
            profile.relayUserId.toString()).filter { it.isNotEmpty() }).distinct()
    }

    @Synchronized
    fun append(message: String) {
        var safe = message
        secrets.forEach { safe = safe.replace(it, "[скрыто]", ignoreCase = true) }
        if (safe.length > 2000) safe = safe.take(2000) + "…"
        while (lines.size >= 300) lines.removeFirst()
        lines.addLast("${OffsetDateTime.now()} $safe")
    }

    @Synchronized
    fun text(): String = lines.joinToString("\n")
}
