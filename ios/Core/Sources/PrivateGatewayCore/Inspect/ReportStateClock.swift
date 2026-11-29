import Foundation

/// Время текущего состояния для отчета: только реальные Date, без пересчета монотонных счетчиков.
public struct ReportStateClock: Sendable {
    private var observed: TunnelStatus?
    private var since: Date?

    public init() {}

    /// При первом чтении неизвестно, когда началось состояние. Только connected несет Date от расширения.
    /// Дальнейшие переходы наблюдаются в приложении; номер попытки сам по себе новым состоянием не считается.
    public mutating func observe(_ status: TunnelStatus, at now: Date = Date()) {
        if let observed, Self.sameState(observed, status) { return }
        if observed == nil {
            since = status.state == .connected && !status.offline && status.error == nil
                ? status.since.flatMap { $0 <= now ? $0 : nil } : nil
        } else {
            since = now
        }
        observed = status
    }

    /// Нельзя разделить историю по другому состоянию или по границе, ставшей будущей после перевода часов.
    public func startedAt(expected: TunnelStatus, now: Date = Date()) -> Date? {
        guard let observed, Self.sameState(observed, expected), let since, since <= now else { return nil }
        return since
    }

    private static func sameState(_ a: TunnelStatus, _ b: TunnelStatus) -> Bool {
        a.state == b.state && a.serverId == b.serverId && a.since == b.since && a.error == b.error &&
            a.offline == b.offline && a.localSiteFilter == b.localSiteFilter
    }
}
