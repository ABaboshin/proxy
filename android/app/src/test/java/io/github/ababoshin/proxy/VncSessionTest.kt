package io.github.ababoshin.proxy

import org.junit.Assert.*
import org.junit.Test
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.util.UUID
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicReference

class VncSessionTest {
    private val profile = ConnectionProfile("test", "example.invalid", 22, "user",
        "SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", 0, UUID(0, 0), "Password", "test-secret",
        null, null, "", "", "", false)

    private class Transport : VncTransport {
        val closed = CountDownLatch(1)
        val closes = AtomicInteger()
        override val input = ByteArrayInputStream(ByteArray(0))
        override val output = ByteArrayOutputStream()
        override fun close() { closes.incrementAndGet(); closed.countDown() }
    }

    private val display = object : RfbDisplay {
        override fun resize(width: Int, height: Int) = Unit
        override fun pixels(x: Int, y: Int, width: Int, height: Int, colors: IntArray) = Unit
        override fun copy(x: Int, y: Int, width: Int, height: Int, sourceX: Int, sourceY: Int) = Unit
    }

    @Test
    fun sshOnlyValidationDoesNotRequireRelayOrVpnAddressesButKeepsAuthenticationChecks() {
        profile.validateSsh()
        assertThrows(IllegalArgumentException::class.java) { profile.validate() }
    }

    @Test
    fun cancellationClosesAPendingConnectionAndRejectsLateResources() {
        val transport = Transport()
        val started = CountDownLatch(1)
        val done = CountDownLatch(1)
        val reported = AtomicReference<String?>()
        val late = Transport()
        val session = VncSession { _, port, register ->
            assertEquals(46421, port)
            register(transport)
            started.countDown()
            check(transport.closed.await(5, TimeUnit.SECONDS))
            register(late)
            transport
        }
        val worker = Thread {
            try { session.run(profile, 46421, display, { fail("Unexpected successful VNC connection.") }, reported::set) }
            finally { done.countDown() }
        }
        worker.start()
        try {
            assertTrue(started.await(5, TimeUnit.SECONDS))
            session.close()
            assertTrue(done.await(5, TimeUnit.SECONDS))
            assertEquals(1, transport.closes.get())
            assertEquals(1, late.closes.get())
            assertNull(reported.get())
            session.close()
            assertEquals(1, transport.closes.get())
        } finally { session.close(); worker.join(5000) }
    }

    @Test
    fun closedVncPeerReportsFailureAndDisposesTheTransport() {
        val transport = Transport()
        val session = VncSession { _, _, register -> register(transport); transport }
        val reported = AtomicReference<String?>()
        session.run(profile, 46421, display, { fail("Unexpected successful VNC connection.") }, reported::set)
        assertNotNull(reported.get())
        assertTrue(reported.get()!!.contains("VNC"))
        assertEquals(1, transport.closes.get())
        assertTrue(session.isClosed)
    }

    @Test
    fun cancellationClosesTcpBeforeSshChannelCleanup() {
        val events = mutableListOf<String>()
        val transport = object : VncTransport {
            override val input = ByteArrayInputStream(ByteArray(0))
            override val output = ByteArrayOutputStream()
            override fun close() { events.add("channel") }
        }
        val socket = object : java.net.Socket() {
            override fun close() { events.add("tcp") }
        }
        val session = VncSession { _, _, register ->
            register(socket)
            register(transport)
            transport
        }
        session.run(profile, 46421, display, {}, {})
        assertEquals(listOf("tcp", "channel"), events)
    }
}
