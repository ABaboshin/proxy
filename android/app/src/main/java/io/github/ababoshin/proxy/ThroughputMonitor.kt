package io.github.ababoshin.proxy

internal enum class ThroughputState { IDLE, LEARNING, NORMAL, POSSIBLY_SLOW }

internal class ThroughputMonitor {
    private val baseline = ArrayDeque<Double>()
    private var slowSeconds = 0.0
    private var recoverySeconds = 0.0
    private var idleSeconds = 0.0
    private var slow = false

    fun observe(bytes: Long, seconds: Double): ThroughputState {
        require(bytes >= 0 && seconds > 0 && seconds <= 30)
        val rate = bytes / seconds
        if (rate < 4 * 1024) {
            idleSeconds = (idleSeconds + seconds).coerceAtMost(300.0)
            if (idleSeconds >= 300) baseline.clear()
            slowSeconds = 0.0
            recoverySeconds = 0.0
            slow = false
            return ThroughputState.IDLE
        }

        idleSeconds = 0.0
        val sampleIsSlow = baseline.size >= 3 && rate < median() / 4
        if (sampleIsSlow) {
            recoverySeconds = 0.0
            slowSeconds = (slowSeconds + seconds).coerceAtMost(30.0)
            if (slowSeconds >= 30) slow = true
        } else {
            slowSeconds = 0.0
            recoverySeconds = (recoverySeconds + seconds).coerceAtMost(15.0)
            if (recoverySeconds >= 15) slow = false
            if (rate >= 128 * 1024) {
                baseline.addLast(rate)
                if (baseline.size > 20) baseline.removeFirst()
            }
        }
        return when {
            slow -> ThroughputState.POSSIBLY_SLOW
            baseline.size < 3 -> ThroughputState.LEARNING
            else -> ThroughputState.NORMAL
        }
    }

    private fun median(): Double {
        val values = baseline.sorted()
        val middle = values.size / 2
        return if (values.size % 2 == 0) (values[middle - 1] + values[middle]) / 2 else values[middle]
    }
}
