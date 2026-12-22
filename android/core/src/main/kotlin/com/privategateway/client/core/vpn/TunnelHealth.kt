package com.privategateway.client.core.vpn

import com.privategateway.client.core.account.AccountApi
import com.privategateway.client.core.settings.RoutingSettings
import com.privategateway.client.core.settings.RuleAction
import com.privategateway.client.core.settings.ServiceSites
import com.privategateway.client.core.settings.SitePattern
import com.privategateway.client.core.xray.PingBatch
import kotlinx.coroutines.withTimeoutOrNull
import java.net.URI

/**
 * Одна последовательность проб на ручное подключение и последующие попытки восстановления.
 * После отказа (включая тайм-аут) следующая штатная попытка проверяет другую цель через тот же VPN.
 * Успешную цель сохраняем, чтобы не ждать каждый раз недоступный адрес. Дополнительных запросов нет.
 */
class TunnelHealth {
    private var preferred: String? = null

    suspend fun probe(
        routing: RoutingSettings,
        timeoutMs: Long,
        recognizesDomains: Boolean = true,
        request: suspend (String) -> TunnelProbeResult,
    ): TunnelProbeResult {
        val targets = targets(routing, recognizesDomains)
        if (targets.isEmpty()) return TunnelProbeResult("NoTunnelTarget")
        val target = preferred?.takeIf { it in targets } ?: targets.first()
        // Внешний срок StartCheck может отменить запрос раньше внутреннего тайм-аута.
        preferred = targets[(targets.indexOf(target) + 1) % targets.size]
        val result = withTimeoutOrNull(timeoutMs) { request(target) } ?: TunnelProbeResult(StartCheck.TIMED_OUT)
        if (result.answered) preferred = target
        return result
    }

    /** Пока есть разрешенная цель по имени, ответ по IP не может скрыть отказ DNS внутри VPN. */
    fun targets(routing: RoutingSettings, recognizesDomains: Boolean = true): List<String> {
        val rules = routing.coreRules
        fun allowed(action: RuleAction?, byDefault: Boolean) = action == RuleAction.Proxy || action == null && byDefault

        // Без поиска имени нельзя исключить совпадение адреса с прямой подсетью. Для доменных правил
        // порядок и условия те же, что в XrayConfig: точное имя, домен с поддоменами, список сервиса.
        val directIp = rules.any { it.action == RuleAction.Direct && SitePattern.isAddress(it.pattern) }
        fun domainAllowed(host: String, byDefault: Boolean): Boolean {
            if (directIp || routing.blockOthers && !recognizesDomains) return false
            val rule = rules.firstOrNull {
                val domain = it.pattern.removePrefix("*.")
                ServiceSites.ofPattern(it.pattern)?.contains(host)
                    ?: (host == domain || !it.isExact && host.endsWith(".$domain"))
            }
            return allowed(rule?.action, byDefault)
        }

        val ip = URI(StartCheck.TARGET).host
        val ipRule = rules.firstOrNull {
            val pattern = it.pattern
            val address = if (':' in pattern) "::ffff:$ip" else ip
            val subnet = if ('/' in pattern) "$address/${pattern.substringAfter('/')}" else address
            SitePattern.normalize(subnet) == pattern
        }

        val site = AccountApi.SITE.resolve("/").toString()
        return buildList {
            // Как при замере задержки. В режиме блокировки первым остается разрешенный сайт приложения.
            val siteAllowed = domainAllowed(AccountApi.SITE.host, true)
            if (routing.blockOthers && siteAllowed) add(site)
            if (domainAllowed(URI(PingBatch.TARGET).host, !routing.blockOthers)) add(PingBatch.TARGET)
            if (!routing.blockOthers && siteAllowed) add(site)
            // Например, при прямой подсети нельзя гарантировать путь домена через VPN.
            if (isEmpty() && allowed(ipRule?.action, !routing.blockOthers)) add(StartCheck.TARGET)
        }
    }
}
