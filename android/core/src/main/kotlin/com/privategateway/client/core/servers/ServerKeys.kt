package com.privategateway.client.core.servers

import java.util.Locale

/**
 * Как узнать тот же сервер — правила десктопа (`SqliteServerCatalog`): дубль — тот же адрес, транспорт, защита и данные
 * доступа под любым названием; при обновлении подписки свой сервер узнается сначала так же, потом по выходу — протокол,
 * адрес, порт и данные доступа: поставщик мог поправить SNI или путь. Ключи — только для сравнения в памяти, в них
 * секреты: не писать в журнал и в базу.
 */
object ServerKeys {
    /** Куда подключаться: протокол, адрес, транспорт и защита — без секретов. */
    fun endpoint(server: ServerDefinition): String = listOf(
        server.protocol.name,
        server.host.lowercase(Locale.ROOT),
        server.port.toString(),
        server.transport.kind.name,
        server.transport.path.orEmpty(),
        server.transport.host.orEmpty(),
        server.transport.serviceName.orEmpty(),
        server.security.kind.name,
        server.security.sni.orEmpty(),
        server.security.realityPublicKey.orEmpty(),
        if (server.transport.kind == TransportKind.Xhttp) server.transport.mode ?: "auto" else "",
    ).joinToString("|")

    /** Дубль при импорте и точное совпадение при обновлении подписки. */
    fun key(server: ServerDefinition): String = endpoint(server) + "|" + credentials(server)

    /** Выход сервера: протокол, адрес, порт и данные доступа. Режим транспорта и защита могут измениться. */
    fun exit(server: ServerDefinition): String =
        listOf(server.protocol.name, server.host.lowercase(Locale.ROOT), server.port.toString(), credentials(server)).joinToString("|")

    // В заголовках XHTTP могут быть токены. Сравниваем нормализованный extra только в секретной части ключа.
    private fun credentials(server: ServerDefinition) = with(server.credentials) {
        listOf(uuid, password, obfsPassword, privateKey, presharedKey, server.transport.extraJson).joinToString("|") { it.orEmpty() }
    }
}
