import Combine
import PrivateGatewayCore
import XCTest
@testable import PrivateGateway

final class ActiveLatencyTests: XCTestCase {
    @MainActor
    func testIneligibleContextsNeverStartANetworkMeasurement() async {
        let answers = PendingLatency()
        let meter = ActiveLatencyMeter(measure: { await answers.next() })
        await meter.watch(context: nil)
        XCTAssertEqual(answers.count, 0)
        XCTAssertNil(meter.milliseconds)

        let connected = TunnelStatus(state: .connected, serverId: "a")
        for state in TunnelState.allCases where state != .connected {
            XCTAssertNil(key(TunnelStatus(state: state, serverId: "a")))
        }
        XCTAssertNil(key(TunnelStatus(state: .connected)))
        XCTAssertNil(key(TunnelStatus(state: .connected, serverId: "")))
        XCTAssertNil(key(TunnelStatus(state: .connected, serverId: "a", offline: true)))
        XCTAssertNil(key(TunnelStatus(state: .connected, serverId: "a", localSiteFilter: true)))
        XCTAssertNil(key(connected, visible: false))
        XCTAssertNil(key(connected, active: false))
        XCTAssertNil(key(connected, paused: true))
        XCTAssertNil(key(connected, blocked: true))
        XCTAssertNil(key(connected, leak: true))
        XCTAssertNotNil(key(connected))
        XCTAssertNotEqual(key(connected), key(TunnelStatus(state: .connected, serverId: "b")))
        XCTAssertNotEqual(key(connected), key(connected, epoch: 1))
    }

    @MainActor
    func testOldSessionCannotPublishAfterANewSessionHasAnswered() async throws {
        let answers = PendingLatency()
        let pause = FirstPause()
        let meter = ActiveLatencyMeter(measure: { await answers.next() }, pause: { try await pause.wait() })
        let first = Task { await meter.watch(context: "old") }
        try await wait { answers.count == 1 }
        let next = Task { await meter.watch(context: "new") }
        try await wait { answers.count == 2 }
        answers.answer(1, 23)
        try await wait { meter.milliseconds == 23 }
        XCTAssertEqual(meter.value(for: "new"), 23)
        XCTAssertNil(meter.value(for: "old"), "в новом кадре прежнее подключение не получает чужой замер")
        XCTAssertNil(meter.value(for: nil))
        answers.answer(0, 999)
        await first.value
        XCTAssertEqual(meter.milliseconds, 23, "поздний ответ и уборка старой задачи не затирают новый пинг")
        next.cancel()
        await next.value
        XCTAssertNil(meter.milliseconds)
    }

    @MainActor
    func testCancellationDuringAnUncooperativeProbeDropsItsLateAnswer() async throws {
        let answers = PendingLatency()
        let meter = ActiveLatencyMeter(measure: { await answers.next() })
        var published: [Int] = []
        let observation = meter.$milliseconds.compactMap { $0 }.sink { published.append($0) }
        defer { observation.cancel() }
        let task = Task { await meter.watch(context: "a") }
        try await wait { answers.count == 1 }
        task.cancel()
        answers.answer(0, 99)
        await task.value
        XCTAssertNil(meter.milliseconds)
        XCTAssertTrue(published.isEmpty, "отмененный ответ не публикуется даже на короткое время перед уборкой")
        XCTAssertEqual(answers.count, 1)
    }

    @MainActor
    private func key(
        _ status: TunnelStatus, visible: Bool = true, active: Bool = true, paused: Bool = false,
        blocked: Bool = false, leak: Bool = false, epoch: UInt64 = 0
    ) -> String? {
        ActiveLatencyMeter.context(status: status, visible: visible, active: active, paused: paused, blocked: blocked, leak: leak, epoch: epoch)
    }

    @MainActor
    private func wait(_ condition: @MainActor () -> Bool) async throws {
        for _ in 0..<500 where !condition() {
            try await Task.sleep(nanoseconds: 10_000_000)
        }
        XCTAssertTrue(condition(), "задача должна дойти до контрольной точки")
    }
}

/// Отвечает в порядке, выбранном тестом; намеренно не реагирует на отмену, как поздний нативный callback.
@MainActor
private final class PendingLatency {
    private var answers: [Int: CheckedContinuation<Int?, Never>] = [:]
    private(set) var count = 0

    func next() async -> Int? {
        let index = count
        count += 1
        return await withCheckedContinuation { answers[index] = $0 }
    }

    func answer(_ index: Int, _ value: Int?) {
        answers.removeValue(forKey: index)?.resume(returning: value)
    }
}

/// Первый проход ждет отмены; ошибочно продолжившаяся старая задача не задерживает проверку на минуту.
private actor FirstPause {
    private var count = 0

    func wait() async throws {
        count += 1
        if count == 1 { try await Task.sleep(nanoseconds: 60_000_000_000) }
    }
}
