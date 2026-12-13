package io.github.ababoshin.proxy

import java.net.InetSocketAddress
import java.net.Socket
import java.nio.ByteBuffer
import java.util.UUID

internal object RelayProbe {
    fun check(localPort: Int, id: UUID, sshPort: Int) {
        val request = ByteBuffer.allocate(26)
            .put(0)
            .putLong(id.mostSignificantBits)
            .putLong(id.leastSignificantBits)
            .put(0)
            .put(1)
            .putShort(sshPort.toShort())
            .put(1)
            .put(byteArrayOf(127, 0, 0, 1))
            .array()
        Socket().use { socket ->
            socket.connect(InetSocketAddress("127.0.0.1", localPort), 10000)
            socket.soTimeout = 10000
            socket.getOutputStream().write(request)
            val response = socket.getInputStream()
            require(response.read() == 0) { "Не удалось проверить ретранслятор." }
            val optionsLength = response.read()
            require(optionsLength >= 0) { "Не удалось проверить ретранслятор." }
            repeat(optionsLength) {
                require(response.read() >= 0) { "Не удалось проверить ретранслятор." }
            }
        }
    }
}
