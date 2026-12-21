package com.privategateway.client.data

import android.content.Context
import androidx.room.Room
import androidx.room.withTransaction
import androidx.test.core.app.ApplicationProvider
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.privategateway.client.FakeBox
import com.privategateway.client.Fixtures
import com.privategateway.client.core.backup.BackupServer
import com.privategateway.client.core.links.LinkParser
import com.privategateway.client.core.servers.Latency
import com.privategateway.client.core.servers.LatencyFailure
import java.net.URI
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.withTimeout
import org.junit.After
import org.junit.Test
import org.junit.runner.RunWith
import kotlin.test.assertEquals
import kotlin.test.assertFalse
import kotlin.test.assertNotNull
import kotlin.test.assertNull
import kotlin.test.assertTrue

@RunWith(AndroidJUnit4::class)
class ServerRepositoryTest {
    private val context = ApplicationProvider.getApplicationContext<Context>()
    private val database = Room.inMemoryDatabaseBuilder(context, AppDatabase::class.java).allowMainThreadQueries().build()
    private val box = FakeBox()
    private val repository = ServerRepository(database, box)

    @After
    fun close() = database.close()

    @Test
    fun `network change during a pending database write cannot publish an old ping as fresh`() = runBlocking<Unit> {
        repository.add(listOf(Fixtures.servers().first()))
        val id = repository.servers.first().single().id
        val started = CompletableDeferred<Unit>()
        val holding = CompletableDeferred<Unit>()
        val release = CompletableDeferred<Unit>()
        val transaction = async(Dispatchers.IO) {
            database.withTransaction {
                holding.complete(Unit)
                release.await()
            }
        }
        holding.await()
        val pending = async(Dispatchers.IO) {
            started.complete(Unit)
            repository.setLatency(mapOf(id to Latency.of(42)), networkId = "old-network", connectionId = "old-session")
        }
        try {
            started.await()
            assertFalse(pending.isCompleted)
            repository.markLatencyStale(networkId = "new-network", connectionId = "new-session")
        } finally {
            release.complete(Unit)
        }
        withTimeout(10_000) { transaction.await() }
        withTimeout(10_000) { pending.await() }
        assertTrue(assertNotNull(repository.latencyChecks.value[id]).stale)
        assertEquals(42, repository.servers.first().single().latency?.ms, "предыдущий результат можно хранить, но нельзя выдавать за актуальный")
    }

    @Test
    fun `every fixture server comes back as it went in`() = runBlocking<Unit> {
        val servers = Fixtures.servers()
        assertTrue(servers.size >= 15, "эталонов слишком мало: ${servers.size}")
        // Дубль не добавляется — остается первый с этим отпечатком.
        val unique = servers.distinctBy { Fixtures.identity(it) }.associateBy { Fixtures.identity(it) }

        val result = repository.add(servers)
        assertEquals(unique.size, result.added)
        assertEquals(servers.size - unique.size, result.duplicates)

        val items = repository.servers.first()
        assertEquals(unique.size, items.size)
        for (item in items) {
            val loaded = assertNotNull(repository.load(item.id), item.displayName)
            assertEquals(unique[Fixtures.identity(loaded)], loaded, item.displayName)
            assertEquals(loaded.port, item.port)
            assertEquals(loaded.protocol, item.protocol)
        }
    }

    @Test
    fun `flag comes from the server address and falls back to the flag in the link name`() = runBlocking<Unit> {
        val countries = FakeCountries(mutableMapOf("198.51.100.7" to "DE"))
        val repository = ServerRepository(database, box, countries)
        val base = Fixtures.servers().first()
        repository.add(listOf(base.copy(name = "A", host = "198.51.100.7", countryCode = "NL"), base.copy(name = "B", host = "vpn.example.com", countryCode = "FI")))

        val items = repository.servers.first().associateBy { it.linkName }
        assertEquals("DE", items.getValue("A").countryCode, "страна адреса — как флаг десктопа, важнее флага в названии")
        assertEquals("FI", items.getValue("B").countryCode, "адрес не цифрами (DNS телефон не спрашивает) — флаг из названия")
        assertEquals("NL", repository.load(items.getValue("A").id)?.countryCode, "ссылка выгружается с флагом из названия, как пришла")
        assertEquals(listOf("198.51.100.7", "vpn.example.com"), countries.asked.sorted())
    }

    @Test
    fun `saved servers get their address country at start and again with a new database`() = runBlocking<Unit> {
        val base = Fixtures.servers().first().copy(name = "A", host = "198.51.100.7", countryCode = "")
        repository.add(listOf(base))
        // Как после миграции 3 → 4: страну адреса еще не определяли.
        database.servers().forgetAddressCountries()
        val countries = FakeCountries(mutableMapOf("198.51.100.7" to "DE"))
        val located = ServerRepository(database, box, countries)
        assertEquals("", located.servers.first().single().countryCode)

        located.locate()
        assertEquals("DE", located.servers.first().single().countryCode)

        countries.codes["198.51.100.7"] = "SE"
        located.locate()
        assertEquals("DE", located.servers.first().single().countryCode, "та же геобаза — определенное не пересчитывается")

        countries.renewed = true
        located.locate()
        assertEquals("SE", located.servers.first().single().countryCode, "новая геобаза — страны заново")
    }

    @Test
    fun `unknown country is retried without an application update`() = runBlocking<Unit> {
        val countries = FakeCountries(mutableMapOf())
        val located = ServerRepository(database, box, countries)
        located.add(listOf(Fixtures.servers().first().copy(name = "A", host = "vpn.example.com", countryCode = "")))
        located.locate()
        assertEquals("", located.servers.first().single().countryCode)
        countries.codes["vpn.example.com"] = "US"
        located.locate()
        assertEquals("US", located.servers.first().single().countryCode)
    }

    /** Геобаза теста: адрес → код; [renewed] — как после обновления приложения. */
    private class FakeCountries(val codes: MutableMap<String, String>) : CountryLookup {
        val asked = java.util.concurrent.CopyOnWriteArrayList<String>()
        var renewed = false

        override suspend fun country(host: String): String {
            asked += host
            return codes[host].orEmpty()
        }

        override suspend fun renewed() = renewed
    }

    @Test
    fun `address and keys are stored only sealed`() = runBlocking<Unit> {
        val servers = Fixtures.servers()
        repository.add(servers)
        val entities = database.servers().all()
        assertEquals(entities.size, box.sealed)
        for (entity in entities) {
            val server = assertNotNull(repository.load(entity.id))
            val open = listOf(entity.id, entity.name, entity.countryCode, entity.protocol, entity.security, entity.transport).joinToString("|")
            // Адрес открыт только в названии, если названия в ссылке не было: тогда сервер называется адресом (как на
            // десктопе). Ключи и пароли не открыты никогда.
            val secrets = listOfNotNull(
                server.host.takeIf { it != entity.name },
                server.credentials.uuid,
                server.credentials.password,
                server.credentials.privateKey,
                server.credentials.presharedKey,
            ).filter { it.length >= 4 }
            for (secret in secrets) {
                assertFalse(open.contains(secret), "${entity.name}: «$secret» лежит открыто")
                assertFalse(String(entity.sealed, Charsets.UTF_8).contains(secret), "${entity.name}: запечатанное не прошло через SecretBox")
            }
        }
    }

    @Test
    fun `the same server under another name is a duplicate`() = runBlocking<Unit> {
        val server = Fixtures.servers().first()
        assertEquals(AddResult(1, 0), repository.add(listOf(server)))
        assertEquals(AddResult(0, 1), repository.add(listOf(server.copy(name = "Другое название"))))
        assertEquals(AddResult(1, 0), repository.add(listOf(server.copy(port = server.port % 65535 + 1))))
    }

    @Test
    fun `preview counts duplicates the same way as adding and writes nothing`() = runBlocking<Unit> {
        val servers = Fixtures.servers().distinctBy { Fixtures.identity(it) }.take(3)
        repository.add(servers.take(1))

        // Сохраненный, новый и повтор внутри самого текста — как CountDuplicates десктопа.
        val incoming = listOf(servers[0].copy(name = "Другое название"), servers[1], servers[1], servers[2])
        assertEquals(ImportCount(duplicates = 2, renewals = 0), repository.count(incoming))
        assertEquals(1, repository.servers.first().size, "предпросмотр ничего не пишет")
        assertEquals(AddResult(2, 2), repository.add(incoming))
    }

    @Test
    fun `the same server imported again takes the pinned certificate and keeps its name`() = runBlocking<Unit> {
        val insecure = assertNotNull(LinkParser.parse("trojan://pw-a@198.51.100.1:443?sni=example.com&allowInsecure=1#Self-signed").server)
        assertEquals(AddResult(1, 0), repository.add(listOf(insecure)))
        val id = repository.servers.first().single().id
        repository.rename(id, "Мой сервер")

        // Тот же сервер с закрепленным сертификатом — дубль, но защита берется из новой ссылки (решение 484): предпросмотр
        // считает это заранее, добавление — в итоге.
        val pinned = assertNotNull(LinkParser.parse("trojan://pw-a@198.51.100.1:443?sni=example.com&pcs=a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90#Pinned").server)
        assertEquals(ImportCount(duplicates = 1, renewals = 1), repository.count(listOf(pinned)))
        assertEquals(ImportCount(duplicates = 1, renewals = 0, duplicateName = "Мой сервер"), repository.count(listOf(insecure)), "та же защита — показываем имя из списка")
        assertEquals(AddResult(0, 1, renewed = 1), repository.add(listOf(pinned)))
        assertEquals(ImportCount(duplicates = 1, renewals = 0, duplicateName = "Мой сервер"), repository.count(listOf(pinned)), "защита уже взята")

        val loaded = assertNotNull(repository.load(id))
        assertEquals(listOf("a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90"), loaded.security.pinnedPeerCertSha256)
        assertFalse(loaded.security.allowInsecure)
        assertEquals("Мой сервер", repository.servers.first().single().displayName, "свое название остается")
    }

    @Test
    fun `a server of a subscription with an address takes its protection only from the refresh`() = runBlocking<Unit> {
        val pin = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90"
        val subscribed = assertNotNull(LinkParser.parse("trojan://pw-a@198.51.100.1:443?sni=example.com&allowInsecure=1#A").server)
        val fromFile = assertNotNull(LinkParser.parse("trojan://pw-b@198.51.100.2:443?sni=example.com&allowInsecure=1#B").server)
        repository.add(listOf(subscribed), "Провайдер", URI("https://example.com/sub/not-a-real-token"))
        repository.add(listOf(fromFile), "Из файла")
        val ids = repository.servers.first().associate { it.linkName to it.id }

        // Сервер подписки с адресом ведет ее обновление, иначе импорт и обновление переписывали бы защиту по очереди; группа без
        // адреса (профиль из файла) не обновляется — ее сервер берет защиту из импорта, как «Мои серверы» (как у десктопа).
        val pinned = listOf(
            assertNotNull(LinkParser.parse("trojan://pw-a@198.51.100.1:443?sni=example.com&pcs=$pin#A").server),
            assertNotNull(LinkParser.parse("trojan://pw-b@198.51.100.2:443?sni=example.com&pcs=$pin#B").server),
        )
        assertEquals(ImportCount(duplicates = 2, renewals = 1), repository.count(pinned))
        assertEquals(AddResult(0, 2, renewed = 1), repository.add(pinned))

        assertNull(assertNotNull(repository.load(ids.getValue("A"))).security.pinnedPeerCertSha256)
        assertEquals(listOf(pin), assertNotNull(repository.load(ids.getValue("B"))).security.pinnedPeerCertSha256)
    }

    @Test
    fun `renewal keeps a favorite set while the import was sealing`() = runBlocking<Unit> {
        val box = GatedBox()
        val slow = ServerRepository(database, box)
        val insecure = assertNotNull(LinkParser.parse("trojan://pw-f@198.51.100.5:443?sni=example.com&allowInsecure=1#F").server)
        slow.add(listOf(insecure))
        val id = slow.servers.first().single().id

        // Импорт прочитал строки и запечатывает новое описание; тем временем пользователь отметил сервер избранным. Обновляется
        // только описание — отметка остается.
        val pinned = assertNotNull(LinkParser.parse("trojan://pw-f@198.51.100.5:443?sni=example.com&pcs=${"ab".repeat(32)}#F").server)
        box.gate = true
        val import = async(Dispatchers.Default) { slow.add(listOf(pinned)) }
        assertTrue(box.sealing.await(5, TimeUnit.SECONDS), "импорт дошел до запечатывания")
        slow.setFavorite(id, true)
        box.release.countDown()

        assertEquals(AddResult(0, 1, renewed = 1), import.await())
        assertTrue(slow.servers.first().single().favorite)
        assertEquals(listOf("ab".repeat(32)), assertNotNull(slow.load(id)).security.pinnedPeerCertSha256)
    }

    @Test
    fun `subscription refresh keeps a favorite and own name set while it was sealing`() = runBlocking<Unit> {
        val box = GatedBox()
        val slow = ServerRepository(database, box)
        val server = assertNotNull(LinkParser.parse("trojan://pw-s@198.51.100.6:443?sni=example.com#S").server)
        slow.add(listOf(server), "Провайдер", URI("https://example.com/sub/not-a-real-token"))
        val group = slow.groups.first().single().id
        val id = slow.servers.first().single().id

        // Обновление подписки прочитало строки и запечатывает новое описание; тем временем — избранное и свое название.
        box.gate = true
        val refresh = async(Dispatchers.Default) { slow.applyUpdate(group, listOf(server.copy(name = "S2")), selectedId = null) }
        assertTrue(box.sealing.await(5, TimeUnit.SECONDS), "обновление дошло до запечатывания")
        slow.setFavorite(id, true)
        slow.rename(id, "Мой")
        box.release.countDown()
        refresh.await()

        val item = slow.servers.first().single()
        assertTrue(item.favorite)
        assertEquals("Мой", item.displayName)
        assertEquals("S2", item.linkName, "описание — из нового списка")
    }

    /** Ящик, который по команде останавливается на запечатывании, пока тест не отпустит: гонка — без расчета на время. */
    private class GatedBox : SecretBox {
        private val box = FakeBox()
        val sealing = CountDownLatch(1)
        val release = CountDownLatch(1)

        @Volatile
        var gate = false

        override fun seal(plain: ByteArray): ByteArray {
            if (gate) {
                sealing.countDown()
                release.await(5, TimeUnit.SECONDS)
            }

            return box.seal(plain)
        }

        override fun open(sealed: ByteArray): ByteArray = box.open(sealed)
    }

    @Test
    fun `a server that does not open is listed but not loaded`() = runBlocking<Unit> {
        // Ключ Keystore утерян (сброс устройства, восстановление чужой базы): сервер виден, удалить его можно, подключиться — нет.
        database.servers().insertAll(
            listOf(ServerEntity("broken", "Сломанный", "NL", "Vless", "Reality", "Tcp", 443, 0, 0L, byteArrayOf(1, 2, 3))),
        )
        assertEquals(listOf("broken"), repository.servers.first().map { it.id })
        assertNull(repository.load("broken"))
        repository.delete("broken")
        assertTrue(repository.servers.first().isEmpty())
    }

    @Test
    fun `adds at the same time do not add the same servers twice`() = runBlocking<Unit> {
        val slow = ServerRepository(database, FakeBox(delayMillis = 20))
        val servers = Fixtures.servers().distinctBy { Fixtures.identity(it) }.take(5)
        val results = (1..3).map { async(Dispatchers.Default) { slow.add(servers) } }.awaitAll()
        assertEquals(servers.size, results.sumOf { it.added })
        assertEquals(2 * servers.size, results.sumOf { it.duplicates })
        val stored = database.servers().all()
        assertEquals(servers.map { it.name }, stored.map { it.name })
        assertEquals(servers.indices.toList(), stored.map { it.position })
    }

    @Test
    fun `own name is shown in the list while the link keeps its name`() = runBlocking<Unit> {
        val server = Fixtures.servers().first()
        repository.add(listOf(server))
        val stored = database.servers().all().single()
        // Свое название — только для списка; подписка узнает сервер по названию из ссылки, «Поделиться» отдает его же.
        database.servers().delete(stored.id)
        database.servers().insertAll(
            listOf(
                ServerEntity(
                    stored.id, stored.name, stored.countryCode, stored.protocol, stored.security, stored.transport, stored.port,
                    stored.position, stored.addedAt, stored.sealed, customName = "Мой сервер",
                ),
            ),
        )
        assertEquals("Мой сервер", repository.servers.first().single().displayName)
        assertEquals(server.name, repository.servers.first().single().linkName)
        assertEquals(server.name, assertNotNull(repository.load(stored.id)).name)
    }

    @Test
    fun `new servers go after the old ones`() = runBlocking<Unit> {
        val servers = Fixtures.servers().distinctBy { Fixtures.identity(it) }
        repository.add(servers.take(2))
        repository.add(servers.drop(2).take(2))
        assertEquals(servers.take(4).map { it.name }, repository.servers.first().map { it.linkName })
    }

    @Test
    fun `latency is stored per server and never measured stays null`() = runBlocking<Unit> {
        val servers = Fixtures.servers().distinctBy { Fixtures.identity(it) }.take(3)
        repository.add(servers)
        val (fast, silent, never) = repository.servers.first().map { it.id }

        repository.setLatency(mapOf(fast to Latency.of(42), silent to Latency.failed(LatencyFailure.NoResponse)))
        val items = repository.servers.first().associateBy { it.id }
        assertEquals(Latency.of(42), items.getValue(fast).latency)
        assertEquals(Latency.failed(LatencyFailure.NoResponse), items.getValue(silent).latency)
        assertNull(items.getValue(never).latency, "не мерили — не «нет ответа»")

        repository.setLatency(mapOf(silent to Latency.of(7)))
        assertEquals(Latency.of(7), repository.servers.first().single { it.id == silent }.latency, "новый замер снимает причину")
    }

    @Test
    fun `groups and their servers come out for the list`() = runBlocking<Unit> {
        val servers = Fixtures.servers().distinctBy { Fixtures.identity(it) }
        repository.add(servers.take(2), "Провайдер")
        repository.add(servers.drop(2).take(1))
        val group = repository.subscriptionRefs.first().single()
        assertEquals("Провайдер", group.name)
        assertNull(group.updatedAt, "профиль без адреса не обновлялся")
        assertEquals(listOf(group.id, group.id, null), repository.servers.first().map { it.subscriptionId })
    }

    @Test
    fun `card address comes from the sealed link with ipv6 in brackets`() = runBlocking<Unit> {
        val ipv6 = Fixtures.servers().first { ':' in it.host }
        repository.add(listOf(ipv6))
        val id = repository.servers.first().single().id
        assertEquals("[${ipv6.host}]:${ipv6.port}", repository.address(id))
        assertNull(repository.address("gone"))
    }

    @Test
    fun `exit seen through a server is kept sealed`() = runBlocking<Unit> {
        // Решение 583: у сервера «VPS + прокси» сайты видят выход прокси за ним, а не адрес подключения.
        repository.add(listOf(Fixtures.servers().first()))
        val id = repository.servers.first().single().id
        assertNull(repository.exit(id), "еще не мерили")

        repository.rememberExit(id, "203.0.113.90")
        assertEquals("203.0.113.90", repository.exit(id))
        val sealed = assertNotNull(assertNotNull(database.servers().byId(id)).sealedExit)
        assertFalse(String(sealed, Charsets.ISO_8859_1).contains("203.0.113.90"), "выход лежит открыто")
        val writes = box.sealed
        repository.rememberExit(id, "203.0.113.90")
        assertEquals(writes, box.sealed, "тот же выход не перезаписывается")

        repository.rememberExit(id, "203.0.113.91")
        assertEquals("203.0.113.91", repository.exit(id), "новый замер заменяет прежний")
        repository.rememberExit("gone", "203.0.113.90")
        assertNull(repository.exit("gone"))
    }

    @Test
    fun `backup restores own names and favorites of new and existing servers`() = runBlocking<Unit> {
        // Решение пользователя 2026-11-03 (DECISIONS.md, п. 2): имя и избранное — из копии, и тем серверам, что уже есть.
        val (first, second) = Fixtures.servers().distinctBy { Fixtures.identity(it) }.take(2)
        repository.add(listOf(first, second))
        val items = repository.servers.first()
        val firstId = items.single { Fixtures.identity(assertNotNull(repository.load(it.id))) == Fixtures.identity(first) }.id
        val secondId = items.single { it.id != firstId }.id
        repository.rename(secondId, "Старое имя")
        repository.setFavorite(secondId, true)

        repository.restoreMarks(
            listOf(
                BackupServer(assertNotNull(repository.shareLink(firstId)), "Работа", favorite = true),
                BackupServer(assertNotNull(repository.shareLink(secondId)), null, favorite = false),
                BackupServer("vless://не-ссылка", "Чужой", favorite = true),
            ),
        )

        val after = repository.servers.first().associateBy { it.id }
        assertEquals("Работа", after.getValue(firstId).customName)
        assertTrue(after.getValue(firstId).favorite)
        assertNull(after.getValue(secondId).customName, "в копии своего имени нет — снова имя из ссылки")
        assertFalse(after.getValue(secondId).favorite)
        assertEquals(2, after.size, "сервера, которого нет в списке, копия не добавляет")
    }
}
