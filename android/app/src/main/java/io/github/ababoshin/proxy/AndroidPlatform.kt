package io.github.ababoshin.proxy

import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.os.ParcelFileDescriptor
import android.system.OsConstants
import libbox.*
import java.net.NetworkInterface as JavaNetworkInterface

internal class AndroidPlatform(
    private val service: ProxyVpnService,
    private val engineNotification: () -> Unit,
) : PlatformInterface, AutoCloseable {
    private val connectivity = service.getSystemService(ConnectivityManager::class.java)
    private var tun: ParcelFileDescriptor? = null
    private var callback: ConnectivityManager.NetworkCallback? = null
    private var currentNetwork: Network? = null
    private var tunName: String? = null

    override fun openTun(options: TunOptions): Int {
        check(tun == null) { "VPN уже запущен." }
        val builder = service.Builder().setSession("Proxy").setMtu(options.getMTU()).setBlocking(false)
        fun addresses(iterator: RoutePrefixIterator) {
            while (iterator.hasNext()) iterator.next().let { builder.addAddress(it.address(), it.prefix()) }
        }
        fun routes(iterator: RoutePrefixIterator): Int {
            var count = 0
            while (iterator.hasNext()) {
                iterator.next().let { builder.addRoute(it.address(), it.prefix()) }
                count++
            }
            return count
        }
        addresses(options.inet4Address)
        addresses(options.inet6Address)
        if (options.autoRoute) {
            val count = routes(options.inet4RouteRange) + routes(options.inet6RouteRange)
            check(count > 0) { "Маршруты VPN отсутствуют." }
        }
        val dns = options.getDNSServerAddress()
        while (dns.hasNext()) builder.addDnsServer(dns.next())
        val descriptor = checkNotNull(builder.establish()) { "Не удалось создать VPN-интерфейс." }
        tun = descriptor
        return descriptor.fd
    }

    override fun usePlatformAutoDetectInterfaceControl() = true
    override fun autoDetectInterfaceControl(fd: Int) {
        check(service.protect(fd)) { "Не удалось исключить соединение из VPN." }
    }

    @Synchronized
    override fun startDefaultInterfaceMonitor(listener: InterfaceUpdateListener) {
        check(callback == null)
        fun update() {
            synchronized(this) {
                val candidates = connectivity.allNetworks.filter { network ->
                    val capabilities = connectivity.getNetworkCapabilities(network)
                    capabilities != null && capabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET) &&
                        !capabilities.hasTransport(NetworkCapabilities.TRANSPORT_VPN)
                }
                val active = connectivity.activeNetwork
                val selected = when {
                    active in candidates -> active
                    currentNetwork in candidates -> currentNetwork
                    else -> candidates.firstOrNull()
                }
                currentNetwork = selected
                val name = selected?.let { connectivity.getLinkProperties(it)?.interfaceName }
                val index = name?.let { JavaNetworkInterface.getByName(it)?.index } ?: -1
                val metered = selected?.let {
                    connectivity.getNetworkCapabilities(it)?.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_METERED) == false
                } ?: false
                listener.updateDefaultInterface(name.orEmpty(), index, metered, false)
                service.setUnderlyingNetworks(selected?.let { arrayOf(it) })
            }
        }
        val monitor = object : ConnectivityManager.NetworkCallback() {
            override fun onAvailable(network: Network) = update()
            override fun onLost(network: Network) = update()
            override fun onCapabilitiesChanged(network: Network, capabilities: NetworkCapabilities) = update()
            override fun onLinkPropertiesChanged(network: Network, properties: android.net.LinkProperties) = update()
        }
        connectivity.registerNetworkCallback(
            NetworkRequest.Builder().addCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET)
                .addCapability(NetworkCapabilities.NET_CAPABILITY_NOT_VPN).build(),
            monitor,
        )
        callback = monitor
        update()
    }

    @Synchronized
    override fun closeDefaultInterfaceMonitor(listener: InterfaceUpdateListener) {
        callback?.let { connectivity.unregisterNetworkCallback(it) }
        callback = null
        currentNetwork = null
    }

    override fun getInterfaces(): NetworkInterfaceIterator {
        val entries = connectivity.allNetworks.mapNotNull { network ->
            val capabilities = connectivity.getNetworkCapabilities(network) ?: return@mapNotNull null
            if (capabilities.hasTransport(NetworkCapabilities.TRANSPORT_VPN)) return@mapNotNull null
            val properties = connectivity.getLinkProperties(network) ?: return@mapNotNull null
            val name = properties.interfaceName ?: return@mapNotNull null
            if (name == tunName) return@mapNotNull null
            val system = JavaNetworkInterface.getByName(name) ?: return@mapNotNull null
            libbox.NetworkInterface().apply {
                this.name = name
                index = system.index
                setMTU(system.mtu)
                flags = (if (system.isUp) OsConstants.IFF_UP or OsConstants.IFF_RUNNING else 0) or
                    (if (system.isLoopback) OsConstants.IFF_LOOPBACK else 0) or
                    (if (system.isPointToPoint) OsConstants.IFF_POINTOPOINT else 0) or
                    (if (system.supportsMulticast()) OsConstants.IFF_MULTICAST else 0)
                type = when {
                    capabilities.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) -> Libbox.InterfaceTypeWIFI
                    capabilities.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR) -> Libbox.InterfaceTypeCellular
                    capabilities.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET) -> Libbox.InterfaceTypeEthernet
                    else -> Libbox.InterfaceTypeOther
                }
                metered = !capabilities.hasCapability(NetworkCapabilities.NET_CAPABILITY_NOT_METERED)
                addresses = strings(properties.linkAddresses.map { "${it.address.hostAddress?.substringBefore('%')}/${it.prefixLength}" })
                setDNSServer(strings(properties.dnsServers.mapNotNull { it.hostAddress?.substringBefore('%') }))
                gateway = strings(properties.routes.filter { it.isDefaultRoute }
                    .mapNotNull { it.gateway?.hostAddress?.substringBefore('%') })
            }
        }.distinctBy { it.name }.iterator()
        return object : NetworkInterfaceIterator {
            override fun hasNext() = entries.hasNext()
            override fun next() = entries.next()
        }
    }

    private fun strings(values: List<String>): StringIterator {
        val iterator = values.iterator()
        return object : StringIterator {
            override fun len() = values.size
            override fun hasNext() = iterator.hasNext()
            override fun next() = iterator.next()
        }
    }

    override fun registerMyInterface(name: String) { tunName = name }
    override fun localDNSTransport(): LocalDNSTransport? = null
    override fun underNetworkExtension() = false
    override fun underAppStore() = false
    override fun includeAllNetworks() = false
    override fun readWIFIState(): WIFIState? = null
    override fun clearDNSCache() { ConnectionLog.append("Системный кэш DNS не изменён.") }
    override fun sendNotification(notification: libbox.Notification) = engineNotification()
    override fun cancelNotification(identifier: String, typeID: Int) = Unit
    override fun usePlatformShell() = false
    override fun usePlatformBridge() = false
    override fun tailscaleHostname() = ""
    override fun findConnectionOwner(ipProtocol: Int, sourceAddress: String, sourcePort: Int,
        destinationAddress: String, destinationPort: Int): ConnectionOwner = unsupported()
    override fun startNeighborMonitor(listener: NeighborUpdateListener) = unsupported<Unit>()
    override fun closeNeighborMonitor(listener: NeighborUpdateListener) = unsupported<Unit>()
    override fun checkPlatformShell() = unsupported<Unit>()
    override fun openShellSession(user: PlatformUser, command: String, environ: StringIterator,
        term: String, rows: Int, cols: Int): ShellSession = unsupported()
    override fun lookupUser(username: String): PlatformUser = unsupported()
    override fun lookupSFTPServer(): String = unsupported()
    override fun readSystemSSHHostKey(): String = unsupported()
    override fun createBridge(options: BridgeOptions): BridgeSession = unsupported()

    private fun <T> unsupported(): T = throw UnsupportedOperationException("Функция не поддерживается.")

    override fun close() {
        try {
            callback?.let { connectivity.unregisterNetworkCallback(it) }
        } finally {
            callback = null
            tun?.close()
            tun = null
        }
    }
}
