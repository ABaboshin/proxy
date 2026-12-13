package io.github.ababoshin.proxy

import org.json.JSONArray
import org.json.JSONObject

internal object SingBoxConfig {
    fun create(profile: ConnectionProfile, localPort: Int): String {
        profile.validate()
        require(localPort in 1..65535)
        val dns = JSONObject()
            .put("servers", JSONArray().put(JSONObject()
                .put("type", "udp").put("tag", "direct-dns").put("server", profile.dnsServer)))
            .put("final", "direct-dns")
        val routeRules = JSONArray().put(JSONObject().put("port", 53).put("action", "hijack-dns"))
        if (profile.ipv4Only) {
            dns.put("rules", JSONArray().put(JSONObject()
                .put("query_type", JSONArray().put("AAAA"))
                .put("action", "predefined").put("rcode", "NOERROR")))
            routeRules.put(JSONObject().put("ip_version", 6).put("action", "reject").put("no_drop", true))
        }
        return JSONObject()
            .put("log", JSONObject().put("level", "info").put("timestamp", true))
            .put("dns", dns)
            .put("inbounds", JSONArray().put(JSONObject()
                .put("type", "tun").put("tag", "tun-in")
                .put("address", JSONArray().put(profile.ipv4Address).put(profile.ipv6Address))
                .put("auto_route", true).put("strict_route", true).put("stack", "gvisor")
                .put("dns_mode", "native")))
            .put("outbounds", JSONArray().put(JSONObject()
                .put("type", "vless").put("tag", "ssh-relay")
                .put("server", "127.0.0.1").put("server_port", localPort)
                .put("uuid", profile.relayUserId.toString()).put("packet_encoding", "xudp")))
            .put("route", JSONObject().put("rules", routeRules)
                .put("final", "ssh-relay").put("auto_detect_interface", true))
            .toString()
    }
}
