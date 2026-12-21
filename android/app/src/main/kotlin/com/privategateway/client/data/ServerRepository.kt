package com.privategateway.client.data

import androidx.room.withTransaction
import com.privategateway.client.core.backup.BackupServer
import com.privategateway.client.core.links.LinkParser
import com.privategateway.client.core.links.LinkWriter
import com.privategateway.client.core.servers.Latency
import com.privategateway.client.core.servers.ProxyProtocol
import com.privategateway.client.core.servers.ServerDefinition
import com.privategateway.client.core.servers.ServerFacts
import com.privategateway.client.core.servers.ServerItem
import com.privategateway.client.core.servers.ServerKeys
import com.privategateway.client.core.servers.SubscriptionRef
import com.privategateway.client.core.servers.TransportKind
import com.privategateway.client.core.servers.TransportSecurity
import com.privategateway.client.core.subscriptions.DownloadFailure
import com.privategateway.client.core.subscriptions.SelectedChange
import com.privategateway.client.core.subscriptions.StoredServer
import com.privategateway.client.core.subscriptions.SubscriptionAddress
import com.privategateway.client.core.subscriptions.SubscriptionMerge
import com.privategateway.client.core.subscriptions.UnreadableServer
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.sync.Semaphore
import kotlinx.coroutines.sync.withPermit
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.map
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import java.net.URI
import java.util.UUID
import javax.inject.Inject
import javax.inject.Singleton

/** Итог добавления: новых, уже бывших в списке и сохраненных, которые взяли защиту из новых ссылок (решение 484). */
data class AddResult(val added: Int, val duplicates: Int, val renewed: Int = 0)

/**
 * Предпросмотр импорта (CountDuplicates и CountRenewals десктопа): сколько из серверов уже есть и у скольких сохраненных
 * обновится защита. Ничего не пишется.
 */
data class ImportCount(val duplicates: Int, val renewals: Int, val duplicateName: String? = null)

/**
 * Группа серверов для «Профили и подписки» (доска 12): подписка с адресом (открыто — только маска) или профиль без
 * адреса; последняя неудача обновления — причина и код ответа.
 */
data class GroupItem(
    val id: String,
    val name: String,
    val maskedUrl: String?,
    val servers: Int,
    val updatedAt: Long?,
    val lastAttemptAt: Long?,
    val failure: DownloadFailure?,
    val status: Int?,
) {
    /** Обновляется только подписка с адресом; профиль из ссылок — нет. */
    val canUpdate: Boolean get() = maskedUrl != null
}

/** Итог обновления подписки: сколько серверов пришло и ушло, что стало с выбранным и его название для уведомления. */
data class UpdateResult(val added: Int, val removed: Int, val selected: SelectedChange, val selectedName: String?)

/** Время и актуальность замера этого запуска; прямой путь изолированного ядра не равен пути работающего VPN. */
data class LatencyCheck(
    val at: Long,
    val stale: Boolean = false,
    val lastSuccessMs: Int? = null,
    val lastSuccessAt: Long? = null,
    val networkId: String? = null,
    val connectionId: String? = null,
) {
    val expiresAt: Long get() = at + 5 * 60_000
    fun isStale(now: Long): Boolean = stale || now < at || now >= expiresAt
}

/**
 * Серверы пользователя и их группы. В базе сервер — ссылка, запечатанная ключом Android Keystore ([SecretBox]); открытыми
 * лежат только подписи для списка. Адрес подписки (в нем токен доступа) — тоже только запечатанный, открыто — маска.
 * Дубль — тот же сервер под любым названием: тот же адрес, транспорт, защита и данные доступа (ServerKeys, как у
 * десктопа). Все записи — по одной (Mutex) и одной транзакцией.
 */
@Singleton
class ServerRepository @Inject constructor(
    private val database: AppDatabase,
    private val box: SecretBox,
    private val countries: CountryLookup = CountryLookup.NONE,
) {
    private val dao = database.servers()
    private val subscriptions = database.subscriptions()
    private val checks = MutableStateFlow<Map<String, LatencyCheck>>(emptyMap())
    private val countryChanges = MutableStateFlow(0L)
    private val latencyLock = Any()
    private var currentNetwork: String? = null
    private var currentConnection: String? = null
    val latencyChecks: StateFlow<Map<String, LatencyCheck>> = checks.asStateFlow()

    /** Новое содержимое профилей, даже если ID и видимый флаг прежние. Записи пинга ревизию не меняют. */
    val countryRevision: StateFlow<Long> = countryChanges.asStateFlow()

    fun markLatencyStale(networkId: String? = null, connectionId: String? = null) = synchronized(latencyLock) {
        if (networkId != null) currentNetwork = networkId
        if (connectionId != null) currentConnection = connectionId
        updateChecks { current -> current.mapValues {
            val check = it.value
            if (networkId == null && connectionId == null || networkId != null && check.networkId != networkId || connectionId != null && check.connectionId != connectionId) check.copy(stale = true) else check
        } }
    }

    private fun updateChecks(change: (Map<String, LatencyCheck>) -> Map<String, LatencyCheck>) = synchronized(latencyLock) {
        checks.value = change(checks.value)
    }

    val servers: Flow<List<ServerItem>> = dao.observeAll().map { list -> list.mapNotNull { item(it) } }

    val groups: Flow<List<GroupItem>> = subscriptions.observeWithCounts().map { list -> list.map { group(it) } }

    /** Подписки и профили в их порядке — заголовки групп списка серверов. */
    val subscriptionRefs: Flow<List<SubscriptionRef>> =
        subscriptions.observeAll().map { list -> list.map { SubscriptionRef(it.id, it.name, it.updatedAt) } }

    /** Сколько серверов в «Моих серверах» (без группы). */
    val manualCount: Flow<Int> = dao.observeManualCount()

    /** Добавления по одному: два сразу (двойное нажатие) прочли бы список до вставки и добавили бы те же серверы дважды. */
    private val writes = Mutex()

    /**
     * Добавить серверы; с названием группы — новой группой (подпиской, если есть [url], иначе профилем), без названия — в
     * «Мои серверы» (как у десктопа: адрес без названия не хранится). Та же ссылка подписки или то же название профиля без
     * адреса — в существующую группу, а не во вторую с тем же названием (решение 528).
     */
    suspend fun add(servers: List<ServerDefinition>, group: String? = null, url: URI? = null): AddResult =
        withContext(Dispatchers.IO) { writes.withLock { insert(servers, group?.trim()?.takeIf { it.isNotEmpty() }, url) } }

    /**
     * Сколько из этих серверов уже есть и у скольких сохраненных импорт обновит защиту — для предпросмотра, тем же счетом,
     * что у [add]: дубли внутри самих серверов тоже дубли.
     */
    suspend fun count(servers: List<ServerDefinition>): ImportCount = withContext(Dispatchers.IO) {
        val snapshot = saved(servers.singleOrNull()?.let(ServerKeys::key))
        var duplicates = 0
        val renewed = HashSet<String>()
        for (server in servers) {
            val key = ServerKeys.key(server)
            if (!snapshot.keys.add(key)) {
                duplicates++
                val (entity, stored) = snapshot.renewable[key] ?: continue
                if (stored.security != server.security) {
                    renewed.add(entity.id)
                }
            }
        }

        ImportCount(duplicates, renewed.size, snapshot.duplicateName?.takeIf { renewed.isEmpty() })
    }

    /** Сохраненные серверы для импорта: ключи всех и те, чью защиту может взять из новой ссылки импорт. */
    private class Saved(
        val keys: HashSet<String>,
        val renewable: Map<String, Pair<ServerEntity, ServerDefinition>>,
        val duplicateName: String?,
    )

    private suspend fun saved(singleKey: String? = null): Saved {
        // Сохраненные серверы по ключу: тот же сервер, импортированный снова, берет защиту из новой ссылки (решение 484). Серверы
        // подписки с адресом — нет: их защиту ведет обновление подписки, иначе импорт и обновление переписывали бы ее по очереди.
        val refreshed = subscriptions.all().filter { it.sealedUrl != null }.map { it.id }.toSet()
        val known = HashSet<String>()
        val stored = HashMap<String, Pair<ServerEntity, ServerDefinition>>()
        var duplicateName: String? = null
        for (entity in dao.all()) {
            val server = open(entity) ?: continue
            val key = ServerKeys.key(server)
            known.add(key)
            // У одиночной ссылки покажем имя из списка, даже если пользователь переименовал сервер.
            if (key == singleKey && duplicateName == null) duplicateName = entity.customName ?: entity.name
            if (entity.subscriptionId == null || entity.subscriptionId !in refreshed) {
                stored.putIfAbsent(key, entity to server)
            }
        }

        return Saved(known, stored, duplicateName)
    }

    private suspend fun insert(servers: List<ServerDefinition>, group: String?, url: URI?): AddResult {
        val snapshot = saved()
        val known = snapshot.keys
        val stored = snapshot.renewable
        var position = dao.lastPosition()
        val now = System.currentTimeMillis()
        val existing = when {
            group == null -> null
            url != null -> findSubscription(url)
            else -> subscriptions.all().firstOrNull { it.sealedUrl == null && it.name.trim().equals(group, ignoreCase = true) }?.id
        }
        val groupId = existing ?: group?.let { UUID.randomUUID().toString() }
        val fresh = ArrayList<ServerEntity>()
        val renewed = LinkedHashMap<String, ByteArray>()
        var duplicates = 0
        for (server in servers) {
            val key = ServerKeys.key(server)
            if (!known.add(key)) {
                duplicates++
                val (entity, saved) = stored[key] ?: continue
                if (saved.security != server.security && entity.id !in renewed) {
                    // Название, группа, избранное — прежние; защита (закрепленный сертификат, отпечаток, ALPN) — из новой ссылки.
                    renewed[entity.id] = seal(saved.copy(security = server.security))
                }

                continue
            }

            fresh.add(entity(server, ++position, now, groupId, countries.country(server.host)))
        }

        val subscription = if (group != null && groupId != null && existing == null) {
            SubscriptionEntity(
                id = groupId,
                name = group,
                maskedUrl = url?.let { SubscriptionAddress.mask(it) },
                sealedUrl = url?.let { box.seal(it.toString().toByteArray(Charsets.UTF_8)) },
                position = subscriptions.lastPosition() + 1,
                addedAt = now,
                updatedAt = url?.let { now },
                lastAttemptAt = url?.let { now },
            )
        } else {
            null
        }

        database.withTransaction {
            subscription?.let { subscriptions.insert(it) }
            renewed.forEach { (id, sealed) -> dao.setSealed(id, sealed) }

            dao.insertAll(fresh)
        }
        updateChecks { current -> current.mapValues { if (it.key in renewed) it.value.copy(stale = true) else it.value } }
        if (fresh.isNotEmpty() || renewed.isNotEmpty()) countryChanges.update { it + 1 }

        return AddResult(fresh.size, duplicates, renewed.size)
    }

    /**
     * Свое название и избранное серверов из резервной копии (DECISIONS.md, п. 2) — и только что добавленным, и тем, что уже
     * были: тот же сервер находится по ключу ServerKeys. Восстановление возвращает состояние копии: нет своего названия в
     * копии — у сервера снова название из ссылки. Серверы, которых в списке нет, пропускаются.
     */
    suspend fun restoreMarks(saved: List<BackupServer>) = withContext(Dispatchers.IO) {
        if (saved.isEmpty()) {
            return@withContext
        }

        val ids = buildMap { dao.all().forEach { entity -> open(entity)?.let { putIfAbsent(ServerKeys.key(it), entity.id) } } }
        writes.withLock {
            for (item in saved) {
                val server = LinkParser.parse(item.link).server ?: continue
                val id = ids[ServerKeys.key(server)] ?: continue
                dao.rename(id, item.name?.trim()?.takeIf { it.isNotEmpty() })
                dao.setFavorite(id, item.favorite)
            }
        }
    }

    /** Сервер целиком — для подключения; нет в списке или не открылся (ключ Keystore утерян) — null. */
    suspend fun load(id: String): ServerDefinition? = withContext(Dispatchers.IO) { dao.byId(id)?.let { open(it) } }

    suspend fun delete(id: String) = withContext(Dispatchers.IO) { writes.withLock { dao.delete(id) } }

    /** Подписка с этим адресом уже добавлена ([SubscriptionAddress.same]) — ее id; нет — null (решение 528). */
    suspend fun subscriptionFor(url: URI): String? = withContext(Dispatchers.IO) { findSubscription(url) }

    private suspend fun findSubscription(url: URI): String? =
        subscriptions.all().firstOrNull { it.sealedUrl != null && openUrl(it.sealedUrl)?.let { known -> SubscriptionAddress.same(known, url) } == true }?.id

    private fun openUrl(sealed: ByteArray): URI? = try {
        URI(String(box.open(sealed), Charsets.UTF_8))
    } catch (_: Exception) {
        null
    }

    /**
     * Страны адресов сохраненных серверов для флагов: после новой геобазы (обновление приложения) — заново для всех, иначе —
     * неизвестные страны, включая прежний пустой результат. Ссылку открывает Keystore; DNS имен идет через текущую сеть ОС.
     */
    suspend fun locate() = withContext(Dispatchers.IO) {
        val pending = writes.withLock {
            if (countries.renewed()) dao.forgetAddressCountries()
            dao.withoutAddressCountry()
        }
        val hosts = pending.mapNotNull { entity -> open(entity)?.host?.let { it to entity } }
            .groupBy({ it.first }, { it.second })
        val slots = Semaphore(4)
        coroutineScope {
            hosts.map { (host, entries) -> async {
                // Один DNS-запрос на общий вход; до четырех разных адресов одновременно, без блокировки импорта.
                val code = slots.withPermit { countries.resolvedCountry(host) }
                writes.withLock {
                    for (entity in entries) {
                        val current = dao.byId(entity.id)
                        if (current != null && current.sealed.contentEquals(entity.sealed)) {
                            dao.setAddressCountry(entity.id, code)
                        }
                    }
                }
            } }.awaitAll()
        }
        Unit
    }

    /**
     * Подписки с одним адресом — одна группа (решение 528). До него повторно добавленная ссылка давала вторую группу: ее
     * серверы переходят в самую раннюю, повторы удаляются (выбранный [selectedId] остается), поздние группы удаляются.
     * Повторов нет — ничего не пишется.
     */
    suspend fun mergeSameSubscriptions(selectedId: String?) = withContext(Dispatchers.IO) {
        writes.withLock {
            val addressed = subscriptions.all().mapNotNull { s -> s.sealedUrl?.let { openUrl(it) }?.let { s to it } }
            val merged = HashSet<String>()
            for ((index, pair) in addressed.withIndex()) {
                val (first, firstUrl) = pair
                if (first.id in merged) {
                    continue
                }

                for ((later, laterUrl) in addressed.drop(index + 1)) {
                    if (later.id in merged || !SubscriptionAddress.same(firstUrl, laterUrl)) {
                        continue
                    }

                    val all = dao.all()
                    val keys = all.filter { it.subscriptionId == first.id }.mapNotNull { open(it)?.let(ServerKeys::key) }.toHashSet()
                    database.withTransaction {
                        for (entity in all.filter { it.subscriptionId == later.id }) {
                            val key = open(entity)?.let(ServerKeys::key)
                            if (entity.id != selectedId && key != null && key in keys) {
                                dao.delete(entity.id)
                            } else {
                                dao.moveTo(entity.id, first.id)
                            }
                        }

                        subscriptions.delete(later.id)
                    }

                    merged.add(later.id)
                }
            }
        }
    }

    /** Полный адрес подписки — для загрузки; не открылся (ключ Keystore утерян) или группа — профиль без адреса: null. */
    suspend fun subscriptionUrl(id: String): URI? = withContext(Dispatchers.IO) {
        val sealed = subscriptions.byId(id)?.sealedUrl ?: return@withContext null
        // Не расшифровался (ключ Keystore утерян, данные испорчены) или не адрес — подписку не загрузить: NoAddress.
        try {
            URI(String(box.open(sealed), Charsets.UTF_8))
        } catch (_: Exception) {
            null
        }
    }

    /**
     * Новый список подписки — как `ApplyUpdate` десктопа (SubscriptionMerge): свои серверы узнаются и остаются со своим
     * названием, избранным, задержкой и временем выбора; новые добавляются в группу; пропавшие удаляются, кроме выбранного —
     * он помечается «пропал из подписки» и остается, пока выбран. Подписка — «обновлена сейчас», прошлая неудача снята.
     */
    suspend fun applyUpdate(
        id: String,
        incoming: List<ServerDefinition>,
        selectedId: String?,
        partial: Boolean = false,
    ): UpdateResult = withContext(Dispatchers.IO) {
        writes.withLock {
            val subscription = subscriptions.byId(id) ?: return@withLock UpdateResult(0, 0, SelectedChange.None, null)
            val now = System.currentTimeMillis()
            val all = dao.all()
            val own = ArrayList<StoredServer>()
            val unreadable = ArrayList<UnreadableServer>()
            val elsewhere = HashSet<String>()
            for (entity in all) {
                val server = open(entity)
                when {
                    entity.subscriptionId != id -> server?.let { elsewhere.add(ServerKeys.key(it)) }
                    server == null -> unreadable.add(UnreadableServer(entity.id, entity.name))
                    else -> own.add(StoredServer(entity.id, server))
                }
            }

            val merge = SubscriptionMerge.merge(own, incoming, elsewhere, selectedId, unreadable, partial)
            val byId = all.associateBy { it.id }
            // Запечатывание — до транзакции: Keystore не держит базу. Пишется только описание сервера: избранное, свое название,
            // задержка и время выбора, записанные тем временем, остаются.
            val kept = merge.kept.map { (keptId, server) -> Kept(keptId, server, seal(server), countries.country(server.host)) }

            var position = dao.lastPosition()
            val added = merge.added.map { entity(it, ++position, now, id, countries.country(it.host)) }
            database.withTransaction {
                for ((keptId, server, sealed, country) in kept) {
                    dao.refresh(
                        keptId,
                        server.name,
                        server.countryCode,
                        server.protocol.name,
                        server.security.kind.name,
                        server.transport.kind.name,
                        server.port,
                        sealed,
                        country,
                    )
                }

                dao.insertAll(added)
                if (merge.removed.isNotEmpty()) {
                    dao.deleteIds(merge.removed)
                }

                merge.missing?.let { dao.markMissing(it, now) }
                subscriptions.update(subscription.copy(updatedAt = now, lastAttemptAt = now, lastFailure = null, lastStatus = null))
            }
            val previous = own.associate { it.id to it.server }
            val changed = kept.filter { previous[it.id] != it.server }.map { it.id }.toSet()
            updateChecks { current -> current.filterKeys { it !in merge.removed }.mapValues { if (it.key in changed) it.value.copy(stale = true) else it.value } }
            // Room может объединить промежуточные US → пусто; завершение refresh остается отдельным событием.
            countryChanges.update { it + 1 }

            val missing = merge.missing?.let { byId[it] }
            UpdateResult(added.size, merge.removed.size, merge.selected, missing?.let { it.customName ?: it.name })
        }
    }

    /** Подписка не обновилась: прошлый список остается, запоминаются время попытки, причина и код ответа. */
    suspend fun markFailed(id: String, failure: DownloadFailure, status: Int?) = withContext(Dispatchers.IO) {
        writes.withLock {
            val subscription = subscriptions.byId(id) ?: return@withLock
            subscriptions.update(subscription.copy(lastAttemptAt = System.currentTimeMillis(), lastFailure = failure.name, lastStatus = status))
        }
    }

    /** Новое название и, если дан, новый адрес подписки: с новым адресом прошлая неудача снимается. */
    suspend fun edit(id: String, name: String, url: URI?) = withContext(Dispatchers.IO) {
        writes.withLock {
            val subscription = subscriptions.byId(id) ?: return@withLock
            val renamed = subscription.copy(name = name.trim().ifEmpty { subscription.name })
            subscriptions.update(
                if (url == null) {
                    renamed
                } else {
                    renamed.copy(
                        maskedUrl = SubscriptionAddress.mask(url),
                        sealedUrl = box.seal(url.toString().toByteArray(Charsets.UTF_8)),
                        lastAttemptAt = null,
                        lastFailure = null,
                        lastStatus = null,
                    )
                },
            )
        }
    }

    /** Удалить группу со всеми ее серверами; null — «Мои серверы». Номера удаленных серверов — чтобы снять выбор. */
    suspend fun remove(group: String?): List<String> = withContext(Dispatchers.IO) {
        writes.withLock {
            val ids = (if (group == null) dao.manual() else dao.inGroup(group)).map { it.id }
            database.withTransaction {
                if (group == null) {
                    dao.deleteManual()
                } else {
                    dao.deleteGroup(group)
                    subscriptions.delete(group)
                }
            }

            ids
        }
    }

    suspend fun setFavorite(id: String, favorite: Boolean) = withContext(Dispatchers.IO) { dao.setFavorite(id, favorite) }

    /** Свое название; пустое — снова название из ссылки. */
    suspend fun rename(id: String, name: String?) = withContext(Dispatchers.IO) { dao.rename(id, name?.trim()?.takeIf { it.isNotEmpty() }) }

    /** Сервер выбран пользователем — для «Недавних». */
    suspend fun markUsed(id: String, at: Long = System.currentTimeMillis()) = withContext(Dispatchers.IO) { dao.markUsed(id, at) }

    /** Итоги замера задержки — одной транзакцией: список обновляется порцией, а не по строке. */
    suspend fun setLatency(
        results: Map<String, Latency>,
        networkId: String? = null,
        connectionId: String? = null,
        expected: Map<String, ServerDefinition>? = null,
    ) = withContext(Dispatchers.IO) {
        val at = System.currentTimeMillis()
        writes.withLock {
            val currentResults = results.filter { (id, _) ->
                expected == null || dao.byId(id)?.let { open(it) } == expected[id]
            }
            database.withTransaction {
                for ((id, latency) in currentResults) {
                    dao.setLatency(id, latency.ms, latency.stored)
                }
            }
            updateChecks { current -> current + currentResults.mapValues { (id, latency) ->
                val outdated = networkId != null && currentNetwork != null && networkId != currentNetwork ||
                    connectionId != null && currentConnection != null && connectionId != currentConnection
                LatencyCheck(at, stale = outdated, lastSuccessMs = latency.ms ?: current[id]?.lastSuccessMs,
                    lastSuccessAt = if (latency.ms != null) at else current[id]?.lastSuccessAt, networkId = networkId, connectionId = connectionId)
            } }
        }
    }

    /**
     * Ссылка для «Поделиться» — как запечатана: с названием из ссылки, а не своим (как у десктопа). Ключ Keystore
     * утерян — null. Открывается только по нажатию.
     */
    suspend fun shareLink(id: String): String? = withContext(Dispatchers.IO) {
        val sealed = dao.byId(id)?.sealed ?: return@withContext null
        try {
            String(box.open(sealed), Charsets.UTF_8)
        } catch (_: Exception) {
            null
        }
    }

    /** Адрес сервера для карточки — «адрес:порт», IPv6 в скобках; ссылка не открылась — null. */
    suspend fun address(id: String): String? = load(id)?.let { ServerFacts.address(it.host, it.port) }

    /**
     * Запомнить IP, который сайты видели через сервер (решение 583), — запечатанным: открыто он выдал бы IP одиночного
     * сервера, а адрес сервера на телефоне запечатан (решение 399). Тот же, что уже записан, не перезаписывается; сервера
     * уже нет — ничего.
     */
    suspend fun rememberExit(id: String, ip: String) = withContext(Dispatchers.IO) {
        val entity = dao.byId(id) ?: return@withContext
        if (entity.sealedExit?.let(::openText) != ip) {
            dao.setExit(id, box.seal(ip.toByteArray(Charsets.UTF_8)))
        }
    }

    /**
     * Выходной IP сервера для карточки (решение пользователя 2026-11-08, как у десктопа): последний измеренный через него.
     * Не мерили, ключ Keystore утерян или сервера нет — null («Не измерен»). Открывается только по просьбе карточки.
     */
    suspend fun exit(id: String): String? = withContext(Dispatchers.IO) { dao.byId(id)?.sealedExit?.let(::openText) }

    private fun openText(sealed: ByteArray): String? = try {
        String(box.open(sealed), Charsets.UTF_8)
    } catch (_: Exception) {
        null
    }

    /** Свой сервер подписки после обновления: описание, запечатанная ссылка и страна нового адреса. */
    private data class Kept(val id: String, val server: ServerDefinition, val sealed: ByteArray, val country: String)

    private fun entity(server: ServerDefinition, position: Int, now: Long, group: String?, country: String) = ServerEntity(
        id = UUID.randomUUID().toString(),
        name = server.name,
        countryCode = server.countryCode,
        protocol = server.protocol.name,
        security = server.security.kind.name,
        transport = server.transport.kind.name,
        port = server.port,
        position = position,
        addedAt = now,
        sealed = seal(server),
        subscriptionId = group,
        addressCountry = country,
    )

    private fun seal(server: ServerDefinition) = box.seal(LinkWriter.write(server).toByteArray(Charsets.UTF_8))

    /** Сервер из запечатанной ссылки; название — из ссылки (по нему подписка узнает «изменился»), не свое пользователя. */
    private fun open(entity: ServerEntity): ServerDefinition? {
        val link = try {
            String(box.open(entity.sealed), Charsets.UTF_8)
        } catch (_: Exception) {
            return null
        }

        return LinkParser.parse(link).server?.copy(name = entity.name, countryCode = entity.countryCode)
    }

    private fun item(entity: ServerEntity): ServerItem? = try {
        ServerItem(
            id = entity.id,
            linkName = entity.name,
            // Флаг — по адресу, как у десктопа; адрес не цифрами или без страны — флаг из названия ссылки.
            countryCode = entity.addressCountry?.takeIf { it.isNotEmpty() } ?: entity.countryCode,
            protocol = ProxyProtocol.valueOf(entity.protocol),
            security = TransportSecurity.valueOf(entity.security),
            transport = TransportKind.valueOf(entity.transport),
            port = entity.port,
            subscriptionId = entity.subscriptionId,
            favorite = entity.favorite,
            latency = latency(entity),
            lastUsedAt = entity.lastUsedAt,
            missingSince = entity.missingSince,
            customName = entity.customName,
        )
    } catch (_: IllegalArgumentException) {
        null
    }

    /** Замер: миллисекунды, причина без них (неизвестная — «нет ответа») или null — ни разу не мерили. */
    private fun latency(entity: ServerEntity): Latency? = when {
        entity.latencyMs != null -> Latency.of(entity.latencyMs)
        entity.latencyFailure != null -> Latency.read(entity.latencyFailure)
        else -> null
    }

    private fun group(row: SubscriptionWithCount) = GroupItem(
        id = row.subscription.id,
        name = row.subscription.name,
        maskedUrl = row.subscription.maskedUrl?.let { SubscriptionAddress.shown(it) },
        servers = row.servers,
        updatedAt = row.subscription.updatedAt,
        lastAttemptAt = row.subscription.lastAttemptAt,
        failure = DownloadFailure.parse(row.subscription.lastFailure),
        status = row.subscription.lastStatus,
    )
}
