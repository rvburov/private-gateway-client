package com.privategateway.client.core.updates

import com.privategateway.client.core.account.UpdatesFeed
import kotlinx.coroutines.test.runTest
import org.junit.jupiter.api.Test
import java.security.KeyPair
import java.security.KeyPairGenerator
import java.security.Signature
import java.security.spec.ECGenParameterSpec
import java.util.Base64
import kotlin.test.assertEquals
import kotlin.test.assertFailsWith
import kotlin.test.assertFalse
import kotlin.test.assertNull
import kotlin.test.assertTrue

/** Проверка обновления Android по ленте сайта: подписанный update.json байт в байт, APK по билету сайта, как у службы десктопа. */
class UpdateCheckTest {
    private val key = keyPair()
    private val pem = pem(key)
    private val files = UpdateCheck.FILES
    private val sha = "ab".repeat(32)

    private fun keyPair(): KeyPair = KeyPairGenerator.getInstance("EC").apply { initialize(ECGenParameterSpec("secp256r1")) }.generateKeyPair()

    private fun pem(pair: KeyPair) =
        "-----BEGIN PUBLIC KEY-----\n" + Base64.getMimeEncoder(64, "\n".toByteArray()).encodeToString(pair.public.encoded) + "\n-----END PUBLIC KEY-----\n"

    private fun sign(bytes: ByteArray, pair: KeyPair = key): String =
        Base64.getEncoder().encodeToString(Signature.getInstance("SHA256withECDSA").run { initSign(pair.private); update(bytes); sign() })

    /** update.json как пишет scripts/release.cs; [apk] — строка android-apk в assets (null — APK нет). */
    private fun manifest(
        version: String,
        channel: String = if ('-' in version) "beta" else "stable",
        rollout: Int = 20,
        apk: String? = """{"file":"PrivateGateway-$version-android.apk","sha256":"$sha","size":31457280}""",
        notes: String = "https://private-gateway.duckdns.org/downloads",
        revision: Long? = null,
    ): ByteArray {
        val assets = listOfNotNull(
            """"win-x64-msi":{"file":"PrivateGateway-$version-win-x64.msi","sha256":"${"cd".repeat(32)}","size":52428800}""",
            apk?.let { """"android-apk":$it""" },
        ).joinToString(",")
        return ("""{"version":"$version","channel":"$channel","rollout":$rollout,"published":"2026-11-13T00:00:00Z","notes":"$notes",""" +
            """"highlights":["Обновления с сайта","Установка из приложения"],"assets":{$assets}${revision?.let { ",\"revision\":$it" }.orEmpty()}}""").toByteArray()
    }

    /** Выпуск ленты сайта: манифест base64, подпись и ссылка-билет на APK. */
    private fun release(
        version: String,
        body: ByteArray = manifest(version),
        signature: String = sign(body),
        url: String? = files + "eyJ2IjoiJHZlcnNpb24ifQ.${"A".repeat(43)}",
    ): String {
        val apk = url?.let { """"android-apk":{"url":"$it","expires_at":"2026-11-13T10:30:00Z"}""" } ?: ""
        return """{"version":"$version","channel":"${if ('-' in version) "beta" else "stable"}",""" +
            """"manifest":"${Base64.getEncoder().encodeToString(body)}","signature":"$signature","files":{$apk}}"""
    }

    private fun feed(vararg releases: String) = """{"releases":[${releases.joinToString(",")}]}"""

    /** Сайт: что спросили (канал) и что ответить. */
    private class Site(val answer: UpdatesFeed) {
        val asked = mutableListOf<String>()

        suspend fun get(channel: String): UpdatesFeed {
            asked += channel
            return answer
        }
    }

    private fun check(installed: String, site: Site, keys: List<String> = listOf(pem), bucket: Int? = null): UpdateResult {
        var result: UpdateResult = UpdateResult.Failed
        runTest { result = UpdateCheck.check(installed, keys, site::get, files, bucket) }
        return result
    }

    private fun check(installed: String, json: String, keys: List<String> = listOf(pem), bucket: Int? = null) =
        check(installed, Site(UpdatesFeed.Ok(json)), keys, bucket)

    private fun version(result: UpdateResult) = (result as UpdateResult.Available).version

    @Test
    fun `newer signed release is offered with its apk from the manifest`() {
        val ticket = files + "eyJ2IjoiMC4zLjAifQ.${"B".repeat(43)}"
        val result = check("0.2.1", feed(release("0.3.0", url = ticket), release("0.2.1")))
        assertEquals(
            UpdateResult.Available(
                "0.3.0", ticket, sha, 31457280, "https://private-gateway.duckdns.org/downloads",
                listOf("Обновления с сайта", "Установка из приложения"),
            ),
            (result as UpdateResult.Available).copy(proof = null),
        )
        assertFalse(ticket in result.toString(), "билета нет в toString")
        assertEquals("https://private-gateway.duckdns.org/api/app/updates/files/", UpdateCheck.FILES)
    }

    @Test
    fun `same or older version is up to date`() {
        assertEquals(UpdateResult.UpToDate, check("0.3.0", feed(release("0.3.0"), release("0.2.1"))))
        assertEquals(UpdateResult.UpToDate, check("0.3.0", feed()))
    }

    @Test
    fun `saved signed proof restores offline without retaining its ticket`() = runTest {
        val found = check("0.2.1", feed(release("0.3.0"))) as UpdateResult.Available
        val proof = found.proof!!
        val policies = mutableListOf<UpdatePolicy>()
        val restored = UpdateCheck.restore("0.2.1", listOf(pem), proof, remember = { policies += it; true })!!
        assertEquals(found.version, restored.version)
        assertEquals(found.sha256, restored.sha256)
        assertEquals(found.size, restored.size)
        assertEquals("", restored.url, "билет не сохраняется и не восстанавливается")
        assertEquals(1, policies.size)
        assertNull(UpdateCheck.restore("0.3.0", listOf(pem), proof))
        assertNull(UpdateCheck.restore("0.2.1", listOf(pem), proof.copy(version = "0.9.0")))
        assertNull(UpdateCheck.restore("0.2.1", listOf(pem(keyPair())), proof))
        assertNull(UpdateCheck.restore("0.2.1", listOf(pem), proof.copy(manifest = Base64.getEncoder().encodeToString(manifest("0.9.0")))))
        assertNull(UpdateCheck.restore("0.2.1", listOf(pem), proof, remember = { false }), "история ревизий обязательна и без сети")
    }

    @Test
    fun `offline proof cannot undo a remembered signed stop`() = runTest {
        var latest: UpdatePolicy? = null
        suspend fun remember(policy: UpdatePolicy): Boolean {
            val old = latest
            if (old != null && (policy.revision < old.revision || policy.revision == old.revision && policy.sha256 != old.sha256)) return false
            latest = policy
            return true
        }
        val first = UpdateCheck.check("0.2.1", listOf(pem), { UpdatesFeed.Ok(feed(release("0.3.0", manifest("0.3.0", rollout = 100, revision = 1)))) }, remember = ::remember) as UpdateResult.Available
        val savedProof = first.proof!!
        assertTrue(UpdateCheck.restore("0.2.1", listOf(pem), savedProof, ::remember) != null)
        val stopped = UpdateCheck.check("0.2.1", listOf(pem), { UpdatesFeed.Ok(feed(release("0.3.0", manifest("0.3.0", rollout = 0, revision = 2)))) }, remember = ::remember)
        assertEquals(UpdateResult.UpToDate, stopped)
        assertNull(UpdateCheck.restore("0.2.1", listOf(pem), savedProof, ::remember))
    }

    @Test
    fun `without keys in the app the site is not asked`() {
        val site = Site(UpdatesFeed.Ok(feed(release("0.3.0"))))
        assertEquals(UpdateResult.NotSigned, check("0.2.1", site, keys = emptyList()))
        assertEquals(UpdateResult.NotSigned, check("0.2.1", site, keys = listOf("не ключ")))
        assertTrue(site.asked.isEmpty(), "без ключей — ни одного запроса")
    }

    @Test
    fun `forged signature or tampered manifest is skipped for the previous release`() {
        val forged = release("0.3.0", signature = sign(manifest("0.3.0"), keyPair()))
        assertEquals("0.2.2", version(check("0.2.1", feed(forged, release("0.2.2")))), "подпись чужим ключом")

        // Сайт поменял байт манифеста после подписи (доля раскатки, размер APK) — подпись не сходится.
        val signed = manifest("0.3.0")
        val tampered = String(signed).replace("\"rollout\":20", "\"rollout\":90").toByteArray()
        assertEquals(UpdateResult.Failed, check("0.2.1", feed(release("0.3.0", body = tampered, signature = sign(signed)))))
        val bigger = String(signed).replace("31457280", "31457281").toByteArray()
        assertEquals(UpdateResult.Failed, check("0.2.1", feed(release("0.3.0", body = bigger, signature = sign(signed)))))
        assertEquals(UpdateResult.Failed, check("0.2.1", feed(release("0.3.0", signature = "не base64!"))))
    }

    @Test
    fun `manifest must match its release, channel and rollout`() {
        assertEquals(UpdateResult.Failed, check("0.2.1", feed(release("0.3.0", body = manifest("0.3.1")))), "версия манифеста — не та")
        assertEquals(UpdateResult.UpToDate, check("0.2.1", feed(release("0.3.0", body = manifest("0.3.0", rollout = 0)))), "раскатка остановлена")
        assertEquals(UpdateResult.Failed, check("0.2.1", feed(release("0.3.0", body = manifest("0.3.0", channel = "beta")))), "бета-манифест у обычного выпуска")
        assertEquals("0.3.0", version(check("0.2.1", feed(release("0.3.0", body = manifest("0.3.0", rollout = 1))))), "по кнопке частичная раскатка видна")
    }

    @Test
    fun `the automatic check follows the rollout by the install number`() {
        val json = feed(release("0.3.0", body = manifest("0.3.0", rollout = 20)), release("0.2.2", body = manifest("0.2.2", rollout = 100)))
        assertEquals("0.3.0", version(check("0.2.1", json, bucket = 19)), "доля 20 % — номера 0–19")
        assertEquals("0.2.2", version(check("0.2.1", json, bucket = 20)), "до этой установки 0.3.0 еще не дошла — предыдущая")
        assertEquals("0.3.0", version(check("0.2.1", json)), "по кнопке — новейшая")
        assertFailsWith<IllegalArgumentException> { runTest { UpdateCheck.check("0.2.1", listOf(pem), { UpdatesFeed.Ok(json) }, files, 100) } }
    }

    @Test
    fun `betas reach only beta installs and the channel follows the install`() {
        val json = feed(release("0.3.0-beta.2"), release("0.2.2"))
        val stable = Site(UpdatesFeed.Ok(json))
        assertEquals("0.2.2", version(check("0.2.1", stable)), "обычная версия бет не видит")
        assertEquals(listOf("stable"), stable.asked)
        val beta = Site(UpdatesFeed.Ok(json))
        assertEquals("0.3.0-beta.2", version(check("0.3.0-beta.1", beta)))
        assertEquals(listOf("beta"), beta.asked)
        assertEquals("0.3.0", version(check("0.3.0-beta.2", feed(release("0.3.0")))), "с беты — на выпуск")
    }

    @Test
    fun `release without an apk in its manifest is not offered`() {
        // Манифесты до 0.3.0 APK не содержат; телефону ставить нечего — и предыдущий выпуск тоже не подходит.
        assertEquals(UpdateResult.UpToDate, check("0.2.1", feed(release("0.3.0", body = manifest("0.3.0", apk = null)))))
        assertEquals("0.2.2", version(check("0.2.1", feed(release("0.3.0", body = manifest("0.3.0", apk = null)), release("0.2.2")))))
        val badSha = manifest("0.3.0", apk = """{"file":"a.apk","sha256":"${"AB".repeat(32)}","size":10}""")
        assertEquals(UpdateResult.UpToDate, check("0.2.1", feed(release("0.3.0", body = badSha))), "SHA-256 не строчными hex")
        val noSize = manifest("0.3.0", apk = """{"file":"a.apk","sha256":"$sha","size":0}""")
        assertEquals(UpdateResult.UpToDate, check("0.2.1", feed(release("0.3.0", body = noSize))))
        assertEquals(UpdateResult.UpToDate, check("0.2.1", feed(release("0.3.0", url = null))), "сайт не дал ссылку на APK")
    }

    @Test
    fun `apk link is only a ticket of the site`() {
        val ticket = "eyJ2IjoiMC4zLjAifQ.${"C".repeat(43)}"
        listOf(
            "https://example.com/api/app/updates/files/$ticket",
            "http://private-gateway.duckdns.org/api/app/updates/files/$ticket",
            "https://private-gateway.duckdns.org.example.com/api/app/updates/files/$ticket",
            "https://private-gateway.duckdns.org/api/app/updates/other/$ticket",
            "https://private-gateway.duckdns.org/downloads/$ticket",
            files + "../../evil/$ticket",
            "$files$ticket?redirect=https://example.com",
            files,
        ).forEach { url ->
            assertEquals(UpdateResult.UpToDate, check("0.2.1", feed(release("0.3.0", url = url))), url)
        }
    }

    @Test
    fun `site answers without a feed`() {
        assertEquals(UpdateResult.SignedOut, check("0.2.1", Site(UpdatesFeed.SignedOut)))
        assertEquals(UpdateResult.SignedOut, check("0.2.1", Site(UpdatesFeed.Revoked)))
        assertEquals(UpdateResult.Failed, check("0.2.1", Site(UpdatesFeed.Unreachable)))
        assertEquals(UpdateResult.Failed, check("0.2.1", "<html>не JSON</html>"))
        assertEquals(UpdateResult.Failed, check("0.2.1", "[]"))
        assertEquals(UpdateResult.Failed, check("0.2.1", """{"releases":{}}"""))
        assertEquals(UpdateResult.Failed, check("не версия", feed(release("0.3.0"))))
    }

    @Test
    fun `odd entries of the feed are skipped`() {
        val odd = listOf(
            "7",
            """{"version":"latest","manifest":"e30=","signature":"c2ln"}""",
            """{"version":"0.4.0","manifest":"не base64!","signature":"c2ln"}""",
            """{"version":"0.4.0","signature":"c2ln"}""",
            """{"version":"0.4.0","manifest":"e30=","signature":"${"s".repeat(2000)}"}""",
        )
        assertEquals("0.3.0", version(check("0.2.1", feed(*odd.toTypedArray(), release("0.3.0")))))
        assertEquals(4, UpdateCheck.releases(feed(*odd.toTypedArray(), release("0.3.0")))!!.size, "поврежденные выпуски с версией остаются для результата ошибки проверки")
        odd.drop(2).forEach { broken -> assertEquals(UpdateResult.Failed, check("0.2.1", feed(broken))) }
    }

    @Test
    fun `signed stop and later resume are remembered before rollout filtering`() = runTest {
        val history = mutableMapOf<String, UpdatePolicy>()
        suspend fun remember(policy: UpdatePolicy): Boolean {
            val identity = policy.channel + "/" + policy.version
            val old = history[identity]
            if (old != null && (policy.revision < old.revision || (policy.revision == old.revision && policy.sha256 != old.sha256))) return false
            history[identity] = policy
            return true
        }
        suspend fun find(body: ByteArray, bucket: Int? = null) = UpdateCheck.check(
            "0.2.1", listOf(pem), { UpdatesFeed.Ok(feed(release("0.3.0", body))) }, files, bucket, ::remember,
        )

        val first = manifest("0.3.0", rollout = 100, revision = 1)
        assertEquals("0.3.0", version(find(first)))
        assertEquals(UpdateResult.UpToDate, find(manifest("0.3.0", rollout = 0, revision = 2)))
        assertEquals(2L, history.getValue("stable/0.3.0").revision)
        assertEquals(UpdateResult.Failed, find(first), "правильная старая подпись не отменяет известный стоп")
        assertEquals(UpdateResult.Failed, find(manifest("0.3.0", rollout = 100, revision = 2)), "те же номер и другие байты запрещены")
        assertEquals(UpdateResult.UpToDate, find(manifest("0.3.0", rollout = 20, revision = 3), bucket = 50))
        assertEquals(3L, history.getValue("stable/0.3.0").revision, "ревизия запоминается, даже если доля не дошла до телефона")
        assertEquals("0.3.0", version(find(manifest("0.3.0", rollout = 100, revision = 4))))
    }

    @Test
    fun `all duplicates are checked before an older entry can be offered`() = runTest {
        var seen: UpdatePolicy? = null
        val result = UpdateCheck.check(
            "0.2.1", listOf(pem), { UpdatesFeed.Ok(feed(
                release("0.3.0", manifest("0.3.0", rollout = 100, revision = 1)),
                release("0.3.0", manifest("0.3.0", rollout = 0, revision = 2)),
            )) }, files,
            remember = { policy ->
                val old = seen
                val accepted = old == null || policy.revision > old.revision || (policy.revision == old.revision && policy.sha256 == old.sha256)
                if (accepted) seen = policy
                accepted
            },
        )
        assertEquals(UpdateResult.Failed, result, "повтор старой политики обнаружен, APK не предлагается")
        assertEquals(2L, seen!!.revision)
    }

    @Test
    fun `legacy policy is revision zero and invalid policies never enter storage`() = runTest {
        val policies = mutableListOf<UpdatePolicy>()
        suspend fun find(body: ByteArray, signature: String = sign(body)) = UpdateCheck.check(
            "0.2.1", listOf(pem), { UpdatesFeed.Ok(feed(release("0.3.0", body, signature))) }, files,
            remember = { policies += it; true },
        )
        assertEquals("0.3.0", version(find(manifest("0.3.0"))))
        assertTrue(policies.all { it.revision == 0L })
        policies.clear()
        for (revision in listOf(-1L, UpdatePolicy.MAX_REVISION + 1)) {
            assertEquals(UpdateResult.Failed, find(manifest("0.3.0", revision = revision)))
        }
        for (invalid in listOf("1.5", "1e0", "\"1\"", "null")) {
            val malformed = String(manifest("0.3.0", revision = 1)).replace("\"revision\":1", "\"revision\":$invalid").toByteArray()
            assertEquals(UpdateResult.Failed, find(malformed), "ревизия $invalid не является целым числом JSON")
        }
        val bytes = manifest("0.3.0", revision = 50)
        assertEquals(UpdateResult.Failed, find(bytes, sign(bytes, keyPair())))
        assertEquals(emptyList(), policies, "подпись и обязательные поля проверяются до записи ревизии")
    }

    @Test
    fun `valid current and other channel policies are remembered without treating bad historical entries as update failures`() = runTest {
        val saved = mutableListOf<UpdatePolicy>()
        val result = UpdateCheck.check(
            "0.3.0", listOf(pem), { UpdatesFeed.Ok(feed(
                release("0.3.0", manifest("0.3.0", rollout = 0, revision = 2)),
                release("0.4.0-beta.1", manifest("0.4.0-beta.1", revision = 4)),
                release("0.2.1", signature = "invalid"),
            )) }, files,
            remember = { saved += it; true },
        )
        assertEquals(UpdateResult.UpToDate, result)
        assertEquals(setOf("stable/0.3.0/2", "beta/0.4.0-beta.1/4"), saved.map { "${it.channel}/${it.version}/${it.revision}" }.toSet())
    }

    @Test
    fun `notes outside https are dropped, highlights are trimmed`() {
        val body = manifest("0.3.0", notes = "http://private-gateway.duckdns.org/downloads")
        assertNull((check("0.2.1", feed(release("0.3.0", body = body))) as UpdateResult.Available).notes)
        val many = String(manifest("0.3.0")).replace(
            """"highlights":["Обновления с сайта","Установка из приложения"]""",
            """"highlights":[${(1..7).joinToString(",") { "\"${"x".repeat(400)}\"" }},7]""",
        ).toByteArray()
        val highlights = (check("0.2.1", feed(release("0.3.0", body = many))) as UpdateResult.Available).highlights
        assertEquals(5, highlights.size)
        assertTrue(highlights.all { it.length == 300 })
    }

    @Test
    fun `semver orders releases and betas`() {
        val order = listOf("0.1.0-alpha", "0.1.0-beta.1", "0.1.0-beta.2", "0.1.0-beta.11", "0.1.0-rc.1", "0.1.0", "0.1.1", "0.10.0", "1.0.0")
        val parsed = order.map { SemVer.parse(it)!! }
        assertEquals(parsed, parsed.shuffled(java.util.Random(7)).sorted())
        assertNull(SemVer.parse("1.2"))
        assertNull(SemVer.parse("01.2.3"))
        assertNull(SemVer.parse("v1.2.3"))
    }
}
