import XCTest
@testable import JBTheatreTools

/// The passwords part of a settings backup must be byte-for-byte what the suite's apps write and read, so these check
/// the launcher's PBKDF2 seal against the shared known-answer vectors (Fixtures/settings-seal-vectors.json).
final class SettingsSealTests: XCTestCase {
    private struct Vector {
        let kdf: [String: Any]
        let passphrase: String
        let aad: Data
        let plaintext: Data
        let salt: Data
        let nonce: Data
        let ct: String
        let tag: String
    }

    private func hex(_ s: String) -> Data {
        var d = Data()
        var i = s.startIndex
        while i < s.endIndex {
            let j = s.index(i, offsetBy: 2)
            d.append(UInt8(s[i..<j], radix: 16)!)
            i = j
        }
        return d
    }

    private func vectors() throws -> [Vector] {
        let url = try XCTUnwrap(Bundle.module.url(forResource: "settings-seal-vectors", withExtension: "json",
                                                  subdirectory: "Fixtures"))
        let root = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(contentsOf: url)) as? [String: Any])
        let list = try XCTUnwrap(root["vectors"] as? [[String: Any]])
        return list.map {
            Vector(kdf: $0["kdf"] as! [String: Any], passphrase: $0["passphrase"] as! String,
                   aad: Data(($0["aad"] as! String).utf8), plaintext: Data(($0["plaintext"] as! String).utf8),
                   salt: hex($0["salt_hex"] as! String), nonce: hex($0["nonce_hex"] as! String),
                   ct: $0["ct_b64"] as! String, tag: $0["tag_b64"] as! String)
        }
    }

    private func pbkdf2Vector() throws -> Vector {
        try XCTUnwrap(vectors().first { $0.kdf["name"] as? String == "pbkdf2-sha256" })
    }

    func testReproducesThePBKDF2VectorExactly() throws {
        let v = try pbkdf2Vector()
        let rounds = try XCTUnwrap((v.kdf["iterations"] as? NSNumber)?.intValue)
        XCTAssertEqual(rounds, SettingsSeal.pbkdf2Rounds)
        let pw = v.passphrase
        let box = try SettingsSeal.seal(v.plaintext, passphrase: pw, aad: v.aad,
                                        salt: v.salt, nonce: v.nonce, rounds: rounds)
        XCTAssertEqual(box["ct"] as? String, v.ct)
        XCTAssertEqual(box["tag"] as? String, v.tag)
        XCTAssertEqual(box["alg"] as? String, "hmac-sha256-ctr+hmac-sha256")
        let kdf = try XCTUnwrap(box["kdf"] as? [String: Any])
        XCTAssertEqual(kdf["name"] as? String, "pbkdf2-sha256")
        XCTAssertEqual(kdf["salt"] as? String, v.salt.base64EncodedString())
        XCTAssertEqual(box["nonce"] as? String, v.nonce.base64EncodedString())
    }

    func testOpensTheVectorAndRefusesAWrongPassphrase() throws {
        let v = try pbkdf2Vector()
        var kdf = v.kdf
        kdf["salt"] = v.salt.base64EncodedString()
        let box: [String: Any] = ["alg": SettingsSeal.algorithm, "kdf": kdf, "nonce": v.nonce.base64EncodedString(),
                                  "ct": v.ct, "tag": v.tag]
        let pw = v.passphrase, bad = pw + "!"
        XCTAssertEqual(try SettingsSeal.unseal(box, passphrase: pw, aad: v.aad), v.plaintext)
        XCTAssertThrowsError(try SettingsSeal.unseal(box, passphrase: bad, aad: v.aad)) {
            XCTAssertEqual($0 as? SettingsSeal.SealError, .wrongPassphrase)
        }
        // A backup for another app (different aad) doesn't open either.
        XCTAssertThrowsError(try SettingsSeal.unseal(box, passphrase: pw, aad: Data("jbtt-settings|1|psntools".utf8)))
    }

    func testTamperedCiphertextIsRefused() throws {
        let box = try SettingsSeal.seal(Data("secret".utf8), passphrase: "pw", aad: Data("a".utf8), rounds: 100_000)
        var ct = Data(base64Encoded: box["ct"] as! String)!
        ct[0] ^= 1
        var bad = box
        bad["ct"] = ct.base64EncodedString()
        XCTAssertThrowsError(try SettingsSeal.unseal(bad, passphrase: "pw", aad: Data("a".utf8))) {
            XCTAssertEqual($0 as? SettingsSeal.SealError, .wrongPassphrase)
        }
    }

    func testScryptBoxesAreReportedAsNewer() throws {
        let v = try XCTUnwrap(vectors().first { $0.kdf["name"] as? String == "scrypt" })
        var kdf = v.kdf
        kdf["salt"] = v.salt.base64EncodedString()
        let box: [String: Any] = ["alg": SettingsSeal.algorithm, "kdf": kdf, "nonce": v.nonce.base64EncodedString(),
                                  "ct": v.ct, "tag": v.tag]
        let pw = v.passphrase
        XCTAssertThrowsError(try SettingsSeal.unseal(box, passphrase: pw, aad: v.aad)) {
            XCTAssertEqual($0 as? SettingsSeal.SealError, .unsupported)
        }
    }

    func testHostileRoundCountsAreRefused() {
        let box: [String: Any] = ["alg": SettingsSeal.algorithm,
                                  "kdf": ["name": "pbkdf2-sha256", "iterations": 50_000_000, "salt": "AAAA"],
                                  "nonce": "AAAA", "ct": "", "tag": ""]
        XCTAssertThrowsError(try SettingsSeal.unseal(box, passphrase: "x", aad: Data())) {
            XCTAssertEqual($0 as? SettingsSeal.SealError, .wontRun)
        }
    }

    /// Damage is named for what it is, before any passphrase is tried: a box that fails here never reaches the key step.
    func testADamagedBoxIsNamedBeforeThePassphraseIsTried() throws {
        let good = try SettingsSeal.seal(Data("{}".utf8), passphrase: "pw", aad: Data(), rounds: 100_000)
        XCTAssertNoThrow(try SettingsSeal.check(good))
        func text(_ n: Int) -> String { Data(count: n).base64EncodedString() }
        let cases: [(key: String, value: String, want: SettingsSeal.SealError)] = [
            ("alg", "1", .damaged), ("alg", "null", .damaged), ("alg", "\"later\"", .unsupported),
            ("kdf", "[]", .damaged), ("kdf", "null", .damaged),
            ("kdf.name", "7", .damaged), ("kdf.name", "\"scrypt\"", .unsupported),
            ("kdf.iterations", "null", .damaged), ("kdf.iterations", "\"100000\"", .damaged), ("kdf.iterations", "true", .damaged),
            ("kdf.iterations", "100000.5", .damaged), ("kdf.iterations", "99999", .wontRun), ("kdf.iterations", "5000001", .wontRun),
            ("kdf.iterations", "-100000", .wontRun), ("kdf.iterations", "9000000000000000000", .wontRun),
            ("kdf.salt", "\"\(text(15))\"", .damaged), ("nonce", "\"\(text(17))\"", .damaged), ("tag", "\"\(text(31))\"", .damaged),
            ("nonce", "\"*\(text(16))\"", .damaged), ("nonce", "\" \(text(16))\"", .damaged), ("ct", "\"\"", .damaged), ("ct", "3", .damaged),
        ]
        for c in cases {
            let value = try JSONSerialization.jsonObject(with: Data(c.value.utf8), options: .fragmentsAllowed)
            var box = good
            if c.key.hasPrefix("kdf.") {
                var kdf = box["kdf"] as! [String: Any]
                kdf[String(c.key.dropFirst(4))] = value
                box["kdf"] = kdf
            } else { box[c.key] = value }
            XCTAssertThrowsError(try SettingsSeal.check(box), "\(c.key) \(c.value)") {
                XCTAssertEqual($0 as? SettingsSeal.SealError, c.want, "\(c.key) \(c.value)")
            }
        }
        for key in ["alg", "kdf", "nonce", "ct", "tag"] {
            var box = good
            box[key] = nil
            XCTAssertThrowsError(try SettingsSeal.check(box)) { XCTAssertEqual($0 as? SettingsSeal.SealError, .damaged, key) }
        }
    }

    func testPassphraseIsNFCNormalised() throws {
        let composed = "caf\u{00E9}", decomposed = "cafe\u{0301}"
        XCTAssertEqual(SettingsSeal.normalized(composed), SettingsSeal.normalized(decomposed))
        let a = composed, b = decomposed
        let box = try SettingsSeal.seal(Data("x".utf8), passphrase: a, aad: Data(), rounds: 100_000)
        XCTAssertEqual(try SettingsSeal.unseal(box, passphrase: b, aad: Data()), Data("x".utf8))
    }

    func testEmptyPassphraseIsRefused() {
        XCTAssertThrowsError(try SettingsSeal.seal(Data("x".utf8), passphrase: "", aad: Data()))
    }
}
