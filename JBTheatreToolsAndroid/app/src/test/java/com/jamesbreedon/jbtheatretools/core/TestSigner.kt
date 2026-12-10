package com.jamesbreedon.jbtheatretools.core

import net.i2p.crypto.eddsa.EdDSAEngine
import net.i2p.crypto.eddsa.EdDSAPrivateKey
import net.i2p.crypto.eddsa.spec.EdDSANamedCurveTable
import net.i2p.crypto.eddsa.spec.EdDSAPrivateKeySpec
import java.security.MessageDigest
import java.util.Base64

/** A throwaway minisign key made from a synthetic seed (never the suite key). */
internal class TestSigner(seedText: String = "kept-recheck-placeholder-seed", private val keyId: ByteArray = ByteArray(8) { (it + 1).toByte() }) {
    private val spec = EdDSANamedCurveTable.getByName(EdDSANamedCurveTable.ED_25519)
    private val key = EdDSAPrivateKey(EdDSAPrivateKeySpec(MessageDigest.getInstance("SHA-256").digest(seedText.toByteArray()), spec))
    val publicKey: String = b64("Ed".toByteArray() + keyId + key.abyte)

    /** A `.minisig` for [manifest] in minisign's default (prehashed) mode, with [comment] as its trusted comment. */
    fun sign(manifest: ByteArray, comment: String): ByteArray {
        val sig = ed(Blake2b.hash512(manifest))
        val global = ed(sig + comment.toByteArray(Charsets.UTF_8))
        return ("untrusted comment: placeholder\n" + b64("ED".toByteArray() + keyId + sig) +
            "\ntrusted comment: $comment\n" + b64(global) + "\n").toByteArray()
    }

    private fun ed(message: ByteArray): ByteArray =
        EdDSAEngine(MessageDigest.getInstance(spec.hashAlgorithm)).run { initSign(key); update(message); sign() }

    companion object {
        fun b64(bytes: ByteArray): String = Base64.getEncoder().encodeToString(bytes)
    }
}
