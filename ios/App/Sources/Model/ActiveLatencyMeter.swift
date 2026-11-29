import Combine
import Foundation
import PrivateGatewayCore

/// Живой пинг главной: прогретый HTTP через активный туннель; ручная история списка здесь не используется.
@MainActor
final class ActiveLatencyMeter: ObservableObject {
    nonisolated static let interval: UInt64 = 15_000_000_000

    @Published private(set) var milliseconds: Int?
    private var publishedContext: String?
    private var generation: UInt64 = 0
    private let measure: @MainActor () async -> Int?
    private let pause: @Sendable () async throws -> Void

    init(
        measure: @escaping @MainActor () async -> Int? = { await DelayProbe.throughServer() },
        pause: @escaping @Sendable () async throws -> Void = { try await Task.sleep(nanoseconds: ActiveLatencyMeter.interval) }
    ) {
        self.measure = measure
        self.pause = pause
    }

    /// Ключ меняется вместе с сервером, подключением и сетью. nil — главная скрыта или защиту нельзя подтвердить.
    func watch(context: String?) async {
        generation &+= 1
        let current = generation
        publishedContext = nil
        milliseconds = nil
        guard context != nil, !Task.isCancelled else { return }
        defer {
            if current == generation {
                publishedContext = nil
                milliseconds = nil
            }
        }

        while !Task.isCancelled, current == generation {
            let result = await measure()
            guard !Task.isCancelled, current == generation else { return }
            publishedContext = context
            milliseconds = result
            do {
                try await pause()
            } catch {
                return
            }
        }
    }

    /// Старое число скрывается уже в кадре смены состояния, до запуска новой задачи SwiftUI.
    func value(for context: String?) -> Int? {
        context != nil && context == publishedContext ? milliseconds : nil
    }

    /// Измерения не запускаются в фоне, при паузе, утечке, местном фильтре или недоступном туннеле.
    static func context(
        status: TunnelStatus, visible: Bool, active: Bool, paused: Bool, blocked: Bool, leak: Bool, epoch: UInt64
    ) -> String? {
        guard visible, active, !paused, !blocked, !leak, status.state == .connected, !status.offline,
              !status.localSiteFilter, let server = status.serverId, !server.isEmpty else { return nil }
        return "\(server):\(status.since?.timeIntervalSince1970 ?? 0):\(epoch)"
    }
}
