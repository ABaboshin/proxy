package io.github.ababoshin.proxy

import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test
import java.util.UUID

class SingBoxConfigTest {
    private fun profile(ipv4Only: Boolean = false) = ConnectionProfile(
        "test", "example.test", 22, "user", "SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
        18080, UUID.fromString("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"), "Password",
        "private password", null, null, "172.29.0.1/30", "fd00:1234::1/126", "1.1.1.1", ipv4Only,
    )

    @Test
    fun routesBothFamiliesAndKeepsSshCredentialsOutOfEngineConfiguration() {
        val text = SingBoxConfig.create(profile(), 12345)
        val config = JSONObject(text)
        assertFalse(text.contains("private password"))
        assertEquals(2, config.getJSONArray("inbounds").getJSONObject(0).getJSONArray("address").length())
        assertEquals("direct-dns", config.getJSONObject("dns").getString("final"))
        assertFalse(config.getJSONObject("dns").has("rules"))
        assertEquals(1, config.getJSONObject("route").getJSONArray("rules").length())
        val outbound = config.getJSONArray("outbounds").getJSONObject(0)
        assertEquals(12345, outbound.getInt("server_port"))
        assertEquals("xudp", outbound.getString("packet_encoding"))
    }

    @Test
    fun ipv4OnlyBlocksIpv6AfterDnsInterception() {
        val config = JSONObject(SingBoxConfig.create(profile(true), 12345))
        val dnsRule = config.getJSONObject("dns").getJSONArray("rules").getJSONObject(0)
        assertEquals("AAAA", dnsRule.getJSONArray("query_type").getString(0))
        val rules = config.getJSONObject("route").getJSONArray("rules")
        assertEquals("hijack-dns", rules.getJSONObject(0).getString("action"))
        assertEquals(6, rules.getJSONObject(1).getInt("ip_version"))
        assertEquals("reject", rules.getJSONObject(1).getString("action"))
    }
}
