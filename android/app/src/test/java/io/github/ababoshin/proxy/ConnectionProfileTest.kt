package io.github.ababoshin.proxy

import com.jcraft.jsch.HostKeyRepository
import com.jcraft.jsch.JSchException
import org.junit.Assert.*
import org.junit.Test
import java.security.MessageDigest
import java.security.SecureRandom
import java.nio.ByteBuffer
import org.bouncycastle.crypto.params.Ed25519PrivateKeyParameters

class ConnectionProfileTest {
    private val passwordProfile = """
        {"name":"one","host":"server.example","port":22,"username":"user",
         "hostKeyFingerprint":"SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
         "relayPort":18080,"relayUserId":"aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
         "authentication":"Password","password":"secret","privateKeyPath":null,
         "ipv4Address":"172.29.0.1/30","ipv6Address":"fd00:1234::1/126","dnsServer":"1.1.1.1"}
    """.trimIndent()

    @Test
    fun readsWindowsPasswordProfileAndDefaultsToDualStack() {
        val profile = ConnectionProfile.readAll("""{"profiles":[$passwordProfile]}""").single()
        assertEquals("secret", profile.password)
        assertFalse(profile.ipv4Only)
        assertFalse(profile.toString().contains("secret"))
    }

    @Test
    fun readsEmbeddedPrivateKeyAndRejectsMissingKey() {
        val keyProfile = passwordProfile.replace(
            """"authentication":"Password","password":"secret"""",
            """"authentication":"PrivateKey","privateKey":"PRIVATE KEY"""",
        )
        val profile = ConnectionProfile.readAll("""{"profiles":[$keyProfile]}""").single()
        assertEquals("PRIVATE KEY", profile.privateKey)
        val missing = keyProfile.replace(""""privateKey":"PRIVATE KEY"""", """"privateKey":null""")
        assertThrows(IllegalArgumentException::class.java) {
            ConnectionProfile.readAll("""{"profiles":[$missing]}""")
        }
    }

    @Test
    fun rejectsDuplicateNamesAndInvalidHostFingerprints() {
        assertThrows(IllegalArgumentException::class.java) {
            ConnectionProfile.readAll("""{"profiles":[$passwordProfile,$passwordProfile]}""")
        }
        assertNull(ConnectionProfile.fingerprintBytes("SHA256:incorrect"))
    }

    @Test
    fun acceptsOnlyThePinnedSshHostKey() {
        val key = "test-host-key".toByteArray()
        val repository = FingerprintRepository(MessageDigest.getInstance("SHA-256").digest(key))
        assertEquals(HostKeyRepository.OK, repository.check("server.example", key))
        assertEquals(HostKeyRepository.CHANGED, repository.check("server.example", "other-key".toByteArray()))
        assertEquals(HostKeyRepository.CHANGED, repository.check("server.example", null))
    }

    @Test
    fun explainsSshFailuresWithoutEchoingExceptionContent() {
        assertTrue(SshFailure.describe(JSchException("reject HostKey: secret-host")).contains("Отпечаток"))
        assertTrue(SshFailure.describe(JSchException("Auth fail for methods 'password'")).contains("отклонил вход"))
        assertTrue(SshFailure.describe(JSchException("Algorithm negotiation fail: secret")).contains("алгоритмы"))
        assertTrue(SshFailure.describe(JSchException("socket failed", java.net.SocketTimeoutException())).contains("время ожидания"))
        assertFalse(SshFailure.describe(JSchException("private-password")).contains("private-password"))
    }

    @Test
    fun verifiesEd25519UsingTheImplementationAvailableOnAndroid() {
        val key = Ed25519PrivateKeyParameters(SecureRandom())
        val message = "SSH handshake".toByteArray()
        val signer = com.jcraft.jsch.bc.SignatureEd25519()
        signer.init()
        signer.setPrvKey(key.encoded)
        signer.update(message)
        val signature = signer.sign()
        val algorithm = "ssh-ed25519".toByteArray()
        val sshSignature = ByteBuffer.allocate(8 + algorithm.size + signature.size)
            .putInt(algorithm.size).put(algorithm).putInt(signature.size).put(signature).array()
        val verifier = com.jcraft.jsch.bc.SignatureEd25519()
        verifier.init()
        verifier.setPubKey(key.generatePublicKey().encoded)
        verifier.update(message)
        assertTrue(verifier.verify(sshSignature))
        verifier.update("different handshake".toByteArray())
        assertFalse(verifier.verify(sshSignature))
    }
}
