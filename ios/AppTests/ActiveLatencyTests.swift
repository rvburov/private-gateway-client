import Combine
import PrivateGatewayCore
import XCTest
@testable import PrivateGateway

final class ActiveLatencyTests: XCTestCase {
    @MainActor
    func testIneligibleContextsNeverStartANetworkMeasurement() async throws {
        let answers = PendingLatency()
        let meter = ActiveLatencyMeter(measure: { await answers.next() })
        let task = Task {
            await meter.watch(context: nil)
            answers.complete("hidden")
        }
        defer { task.cancel(); answers.finish() }
        try await wait { answers.endedTasks.contains("hidden") }
        await task.value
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
        let first = Task {
            await meter.watch(context: "old")
            answers.complete("old")
        }
        defer { first.cancel(); answers.finish() }
        try await wait { answers.count == 1 }
        let next = Task {
            await meter.watch(context: "new")
            answers.complete("new")
        }
        defer { next.cancel(); answers.finish() }
        try await wait { answers.count == 2 }
        answers.answer(1, 23)
        try await wait { meter.milliseconds == 23 }
        try await wait { pause.entered }
        XCTAssertEqual(meter.value(for: "new"), 23)
        XCTAssertNil(meter.value(for: "old"), "в новом кадре прежнее подключение не получает чужой замер")
        XCTAssertNil(meter.value(for: nil))
        answers.answer(0, 999)
        try await wait { answers.endedTasks.contains("old") }
        await first.value
        XCTAssertEqual(meter.milliseconds, 23, "поздний ответ и уборка старой задачи не затирают новый пинг")
        next.cancel()
        answers.finish()
        try await wait { answers.endedTasks.contains("new") }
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
        let task = Task {
            await meter.watch(context: "a")
            answers.complete("a")
        }
        defer { task.cancel(); answers.finish() }
        try await wait { answers.count == 1 }
        task.cancel()
        answers.answer(0, 99)
        answers.finish()
        try await wait { answers.endedTasks.contains("a") }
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
        guard condition() else {
            XCTFail("задача должна дойти до контрольной точки за ограниченный срок")
            throw WaitFailure.timedOut
        }
    }
}

/// Отвечает в порядке, выбранном тестом; намеренно не реагирует на отмену, как поздний нативный callback.
@MainActor
private final class PendingLatency {
    private var answers: [Int: CheckedContinuation<Int?, Never>] = [:]
    private var closed = false
    private(set) var count = 0
    private(set) var endedTasks: Set<String> = []

    func next() async -> Int? {
        guard !closed else { return nil }
        let index = count
        count += 1
        return await withCheckedContinuation { answers[index] = $0 }
    }

    func answer(_ index: Int, _ value: Int?) {
        answers.removeValue(forKey: index)?.resume(returning: value)
    }

    func complete(_ task: String) { endedTasks.insert(task) }

    /// Даже при провале проверки удерживаемые fake-ответы отпускаются, а новые больше не зависают.
    func finish() {
        closed = true
        let pending = Array(answers.values)
        answers = [:]
        for continuation in pending { continuation.resume(returning: nil) }
    }
}

private enum WaitFailure: Error { case timedOut }

/// Первый проход ждет отмены; ошибочно продолжившаяся старая задача не задерживает проверку на минуту.
@MainActor
private final class FirstPause {
    private var count = 0
    private(set) var entered = false

    func wait() async throws {
        count += 1
        if count == 1 {
            entered = true
            try await Task.sleep(nanoseconds: 60_000_000_000)
        }
    }
}
