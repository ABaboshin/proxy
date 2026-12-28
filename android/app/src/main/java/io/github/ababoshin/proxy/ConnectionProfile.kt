package io.github.ababoshin.proxy

import org.json.JSONArray
import org.json.JSONObject
import java.util.Base64
import java.util.UUID

internal class ConnectionProfile(
    val name: String,
    val host: String,
    val port: Int,
    val username: String,
    val hostKeyFingerprint: String,
    val relayPort: Int,
    val relayUserId: UUID,
    val authentication: String,
    val password: String?,
    val privateKey: String?,
    val passphrase: String?,
    val ipv4Address: String,
    val ipv6Address: String,
    val dnsServer: String,
    val ipv4Only: Boolean,
) {
    fun validate() {
        validateSsh()
        require(relayPort in 1..65535) { "Укажите корректный порт ретранслятора." }
        require(relayUserId != UUID(0, 0)) { "Укажите UUID ретранслятора." }
        require(ipv4Address.isNotBlank() && ipv6Address.isNotBlank() && dnsServer.isNotBlank()) {
            "Укажите адреса туннеля и DNS-сервер."
        }
    }

    fun validateSsh() {
        require(name.isNotBlank()) { "Укажите название профиля." }
        require(host.isNotBlank() && username.isNotBlank()) { "Укажите SSH-сервер и имя пользователя." }
        require(port in 1..65535) { "Укажите корректный порт SSH." }
        require(fingerprintBytes(hostKeyFingerprint) != null) { "Укажите отпечаток ключа SSH в формате SHA256." }
        when (authentication) {
            "Password" -> require(!password.isNullOrEmpty()) { "Укажите пароль SSH." }
            "PrivateKey" -> require(!privateKey.isNullOrBlank()) { "Укажите содержимое закрытого SSH-ключа." }
            else -> throw IllegalArgumentException("Неизвестный способ входа.")
        }
    }

    fun toJson(): JSONObject = JSONObject()
        .put("name", name)
        .put("host", host)
        .put("port", port)
        .put("username", username)
        .put("hostKeyFingerprint", hostKeyFingerprint)
        .put("relayPort", relayPort)
        .put("relayUserId", relayUserId.toString())
        .put("authentication", authentication)
        .put("password", password)
        .put("privateKey", privateKey)
        .put("passphrase", passphrase)
        .put("ipv4Address", ipv4Address)
        .put("ipv6Address", ipv6Address)
        .put("dnsServer", dnsServer)
        .put("ipv4Only", ipv4Only)

    override fun toString(): String = name

    companion object {
        fun fingerprintBytes(value: String): ByteArray? {
            if (!value.startsWith("SHA256:")) return null
            val encoded = value.substring(7)
            if (encoded.contains('=') || encoded.length != 43) return null
            return try {
                Base64.getDecoder().decode("$encoded=").takeIf { it.size == 32 }
            } catch (_: IllegalArgumentException) {
                null
            }
        }

        fun readAll(text: String): List<ConnectionProfile> {
            val array = JSONObject(text).getJSONArray("profiles")
            val names = mutableSetOf<String>()
            return List(array.length()) { index ->
                fromJson(array.getJSONObject(index)).also {
                    it.validate()
                    require(names.add(it.name.lowercase(java.util.Locale.ROOT))) { "Названия профилей должны быть уникальными." }
                }
            }
        }

        fun writeAll(profiles: List<ConnectionProfile>): String {
            val names = mutableSetOf<String>()
            val array = JSONArray()
            profiles.forEach {
                it.validate()
                require(names.add(it.name.lowercase(java.util.Locale.ROOT))) { "Названия профилей должны быть уникальными." }
                array.put(it.toJson())
            }
            return JSONObject().put("profiles", array).toString()
        }

        private fun fromJson(json: JSONObject): ConnectionProfile {
            fun optional(name: String): String? =
                if (!json.has(name) || json.isNull(name)) null else json.getString(name)
            return ConnectionProfile(
                json.getString("name"), json.getString("host"), json.getInt("port"),
                json.getString("username"), json.getString("hostKeyFingerprint"),
                json.getInt("relayPort"), UUID.fromString(json.getString("relayUserId")),
                json.getString("authentication"), optional("password"), optional("privateKey"),
                optional("passphrase"), json.getString("ipv4Address"), json.getString("ipv6Address"),
                json.getString("dnsServer"), json.optBoolean("ipv4Only", false),
            )
        }
    }
}
