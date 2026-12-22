package com.privategateway.client.vpn

import com.privategateway.client.core.servers.LatencyReason
import com.privategateway.client.core.xray.PingBatch
import org.json.JSONArray
import org.json.JSONObject

/** Через Binder выходят только числа и вид сбоя: произвольный native-текст с секретами профиля остается в процессе. */
internal object NativeProbeResponse {
    fun safe(raw: String?): String? = runCatching {
        if (raw == null || raw.length > LatencyProbeService.MAX_REQUEST) return null
        val source = JSONObject(raw)
        val failure = source.failure()
        val success = source.opt("success") == true && failure == null
        val result = JSONObject().put("success", success)
        if (!success) return result.put("error", failure ?: reason(null)).toString()
        val rows = source.optJSONObject("data")?.optJSONArray("results") ?: return null
        if (rows.length() > PingBatch.MAX_CONFIGS) return null
        val results = JSONArray()
        repeat(rows.length()) { index ->
            val row = rows.optJSONObject(index) ?: return null
            val error = row.failure()
            // optBoolean принимает строку "true", а Number.toLong() обрезает дробь. Принимаем только формат libXray.
            val value = JSONObject().put("success", row.opt("success") == true && error == null)
            when (val delay = row.opt("delay")) {
                is Long, is Int -> value.put("delay", delay)
            }
            if (error != null) value.put("error", error)
            results.put(value)
        }
        result.put("data", JSONObject().put("results", results)).toString()
    }.getOrNull()

    private fun JSONObject.failure(): String? {
        if (isNull("error")) return null
        val error = opt("error") as? String ?: return reason(null)
        return error.takeIf { it.isNotBlank() }?.let(::reason)
    }

    private fun reason(raw: String?): String = when (LatencyReason.of(raw)) {
        LatencyReason.Timeout -> "timeout"
        LatencyReason.Dns -> "dns"
        LatencyReason.Tls -> "tls"
        LatencyReason.Connection -> "connection refused"
        null -> "probe failed"
    }
}
