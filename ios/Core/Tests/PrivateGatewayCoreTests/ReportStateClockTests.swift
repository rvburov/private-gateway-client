import Foundation
import XCTest
@testable import PrivateGatewayCore

final class ReportStateClockTests: XCTestCase {
    private let at = Date(timeIntervalSince1970: 1_700_000_000)

    func testInitialUnknownStateDoesNotInventABoundary() {
        var clock = ReportStateClock()
        for state in [TunnelState.off, .connecting, .reconnecting, .error] {
            var initial = ReportStateClock()
            let status = TunnelStatus(state: state, serverId: "a")
            initial.observe(status, at: at)
            XCTAssertNil(initial.startedAt(expected: status, now: at))
        }
        let connected = TunnelStatus(state: .connected, serverId: "a", since: at.addingTimeInterval(-10))
        clock.observe(connected, at: at)
        XCTAssertEqual(clock.startedAt(expected: connected, now: at), connected.since)
        XCTAssertNil(clock.startedAt(expected: TunnelStatus(state: .error, serverId: "a"), now: at))
    }

    func testObservedTransitionsUseWallClockAndRepeatedAttemptsKeepTheirBoundary() {
        var clock = ReportStateClock()
        clock.observe(TunnelStatus(), at: at)
        let connecting = TunnelStatus(state: .connecting, serverId: "a")
        clock.observe(connecting, at: at.addingTimeInterval(1))
        XCTAssertEqual(clock.startedAt(expected: connecting, now: at.addingTimeInterval(2)), at.addingTimeInterval(1))
        let reconnecting = TunnelStatus(state: .reconnecting, serverId: "a", attempt: 1)
        clock.observe(reconnecting, at: at.addingTimeInterval(3))
        var next = reconnecting
        next.attempt = 2
        clock.observe(next, at: at.addingTimeInterval(4))
        XCTAssertEqual(clock.startedAt(expected: next, now: at.addingTimeInterval(5)), at.addingTimeInterval(3))
        next.serverId = "b"
        clock.observe(next, at: at.addingTimeInterval(6))
        XCTAssertEqual(clock.startedAt(expected: next, now: at.addingTimeInterval(7)), at.addingTimeInterval(6))
        XCTAssertNil(clock.startedAt(expected: reconnecting, now: at.addingTimeInterval(7)))
    }

    func testClockRollbackAndFutureConnectedSnapshotHaveNoTrustedBoundary() {
        var clock = ReportStateClock()
        let status = TunnelStatus(state: .connected, serverId: "a", since: at)
        clock.observe(status, at: at)
        XCTAssertNil(clock.startedAt(expected: status, now: at.addingTimeInterval(-1)))
        var initial = ReportStateClock()
        initial.observe(status, at: at.addingTimeInterval(-1))
        XCTAssertNil(initial.startedAt(expected: status, now: at.addingTimeInterval(1)), "изначально будущая отметка не становится доказанной задним числом")
    }

    func testInitialOfflineSnapshotDoesNotClaimTheOldConnectedTime() {
        var clock = ReportStateClock()
        var status = TunnelStatus(state: .connected, serverId: "a", since: at.addingTimeInterval(-100), offline: true)
        clock.observe(status, at: at)
        XCTAssertNil(clock.startedAt(expected: status, now: at))
        status.offline = false
        clock.observe(status, at: at.addingTimeInterval(1))
        XCTAssertEqual(clock.startedAt(expected: status, now: at.addingTimeInterval(2)), at.addingTimeInterval(1))
    }
}
