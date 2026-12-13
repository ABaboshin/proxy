package io.github.ababoshin.proxy

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertThrows
import org.junit.Test
import java.net.ServerSocket
import java.nio.ByteBuffer
import java.util.UUID
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit

class RelayProbeTest {
    @Test
    fun sendsVlessRequestAndAcceptsRelayResponse() {
        val id = UUID.fromString("12345678-1234-5678-9876-123456789abc")
        val pool = Executors.newSingleThreadExecutor()
        try {
            ServerSocket(0).use { server ->
                val request = pool.submit<ByteArray> {
                    server.accept().use { socket ->
                        val data = socket.getInputStream().readNBytes(26)
                        socket.getOutputStream().write(byteArrayOf(0, 0))
                        data
                    }
                }
                RelayProbe.check(server.localPort, id, 22)
                val expected = ByteBuffer.allocate(26).put(0).putLong(id.mostSignificantBits)
                    .putLong(id.leastSignificantBits).put(0).put(1).putShort(22)
                    .put(1).put(byteArrayOf(127, 0, 0, 1)).array()
                assertArrayEquals(expected, request.get(5, TimeUnit.SECONDS))
            }
        } finally {
            pool.shutdownNow()
        }
    }

    @Test
    fun rejectsTruncatedRelayResponse() {
        val pool = Executors.newSingleThreadExecutor()
        try {
            ServerSocket(0).use { server ->
                val relay = pool.submit {
                    server.accept().use { socket ->
                        socket.getInputStream().readNBytes(26)
                        socket.getOutputStream().write(byteArrayOf(0, 1))
                    }
                }
                assertThrows(IllegalArgumentException::class.java) {
                    RelayProbe.check(server.localPort, UUID.randomUUID(), 22)
                }
                relay.get(5, TimeUnit.SECONDS)
            }
        } finally {
            pool.shutdownNow()
        }
    }
}
