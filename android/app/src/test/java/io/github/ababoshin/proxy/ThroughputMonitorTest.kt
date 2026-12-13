package io.github.ababoshin.proxy

import org.junit.Assert.assertEquals
import org.junit.Test

class ThroughputMonitorTest {
    @Test
    fun warnsAfterSustainedSlowTrafficAndRecovers() {
        val monitor = ThroughputMonitor()
        repeat(3) { monitor.observe(1024 * 1024, 5.0) }
        repeat(5) { assertEquals(ThroughputState.NORMAL, monitor.observe(40 * 1024, 5.0)) }
        assertEquals(ThroughputState.POSSIBLY_SLOW, monitor.observe(40 * 1024, 5.0))
        repeat(2) { assertEquals(ThroughputState.POSSIBLY_SLOW, monitor.observe(1024 * 1024, 5.0)) }
        assertEquals(ThroughputState.NORMAL, monitor.observe(1024 * 1024, 5.0))
    }

    @Test
    fun idleTrafficDoesNotTriggerSlowWarning() {
        val monitor = ThroughputMonitor()
        repeat(3) { monitor.observe(1024 * 1024, 5.0) }
        repeat(20) { assertEquals(ThroughputState.IDLE, monitor.observe(0, 5.0)) }
    }
}
