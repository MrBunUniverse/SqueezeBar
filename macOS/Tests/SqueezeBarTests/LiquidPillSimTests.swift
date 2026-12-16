import XCTest
@testable import SqueezeBar

final class LiquidPillSimTests: XCTestCase {
    func testCompletionOnlyOnceAfterFinalSelectionArrives() {
        var completions = 0
        let sim = LiquidPillSim(onArrival: { completions += 1 })
        sim.update(target: rect(0), drag: nil, at: 0)
        advance(sim, from: 0, duration: 1)
        XCTAssertEqual(completions, 0)
        sim.selectionChanged(animated: true)
        sim.update(target: rect(300), drag: nil, at: 1)
        advance(sim, from: 1, duration: 0.1)
        sim.selectionChanged(animated: true)
        sim.update(target: rect(150), drag: nil, at: 1.1)
        XCTAssertEqual(completions, 0)
        advance(sim, from: 1.1, duration: 0.2)
        XCTAssertFalse(sim.isSettled)
        XCTAssertEqual(completions, 1)
        advance(sim, from: 1.3, duration: 1.8)
        XCTAssertTrue(sim.isSettled)
        XCTAssertEqual(completions, 1)
        advance(sim, from: 3.1, duration: 1)
        XCTAssertEqual(completions, 1)
        sim.selectionChanged(animated: false)
        XCTAssertEqual(completions, 2)
        sim.selectionChanged(animated: true)
        sim.update(target: rect(300), drag: nil, at: 4.1)
        sim.snap(to: rect(300), at: 4.2)
        advance(sim, from: 4.2, duration: 2)
        XCTAssertEqual(completions, 2)
    }

    func testArrivalPrecedesSettle() {
        for destination: CGFloat in [100, 300, -100, -300] {
            var elapsed = 0.0
            var arrivals: [Double] = []
            let sim = LiquidPillSim(onArrival: { arrivals.append(elapsed) })
            sim.update(target: rect(0), drag: nil, at: 0)
            sim.selectionChanged(animated: true)
            sim.update(target: rect(destination), drag: nil, at: 0)
            for frame in 1...240 {
                elapsed = Double(frame) / 120
                sim.advance(to: elapsed)
                if sim.isSettled { break }
            }
            XCTAssertTrue(sim.isSettled)
            XCTAssertEqual(arrivals.count, 1)
            guard let arrival = arrivals.first else { continue }
            XCTAssertGreaterThanOrEqual(arrival, 0.15)
            XCTAssertLessThanOrEqual(arrival, 0.3)
            XCTAssertGreaterThan(elapsed - arrival, 0.3)
            print("Liquid pill 0→\(destination) pt: arrival=\(arrival)s, settle=\(elapsed)s")
        }
    }

    private func rect(_ x: CGFloat, width: CGFloat = 96) -> CGRect {
        CGRect(x: x, y: 0, width: width, height: 28)
    }

    private func advance(_ sim: LiquidPillSim, from start: Double, duration: Double) {
        for frame in 1...Int(duration * 120) {
            sim.advance(to: start + Double(frame) / 120)
        }
    }

    func testSingleMoveSettles() {
        let sim = LiquidPillSim()
        sim.update(target: rect(0), drag: nil, at: 0)
        sim.update(target: rect(300), drag: nil, at: 0)
        advance(sim, from: 0, duration: 1.5)
        XCTAssertTrue(sim.isSettled)
    }

    func testRapidReselectionSettles() {
        let sim = LiquidPillSim()
        sim.update(target: rect(0), drag: nil, at: 0)
        for index in 0..<10 {
            let time = Double(index) / 10
            sim.update(target: rect(index.isMultiple(of: 2) ? 300 : 0), drag: nil, at: time)
            advance(sim, from: time, duration: 0.1)
        }
        advance(sim, from: 1, duration: 1.5)
        XCTAssertTrue(sim.isSettled)
    }

    func testReselectionAtMinimumSphereWidthSettles() {
        let probe = LiquidPillSim()
        probe.update(target: rect(0), drag: nil, at: 0)
        probe.update(target: rect(300), drag: nil, at: 0)
        var peakTime = 0.0
        var minWidth = CGFloat.greatestFiniteMagnitude
        var maxOrb: CGFloat = 0
        for frame in 1...60 {
            let time = Double(frame) / 120
            probe.advance(to: time)
            let shape = probe.shape
            let width = shape.maxX - shape.minX
            if width < minWidth { minWidth = width; peakTime = time }
            maxOrb = max(maxOrb, shape.orb)
        }
        // Mid-flight the pill contracts to a circle/sphere near its height (28 pt).
        XCTAssertLessThan(minWidth, 30)
        XCTAssertGreaterThan(maxOrb, 0.9)
        let sim = LiquidPillSim()
        sim.update(target: rect(0), drag: nil, at: 0)
        sim.update(target: rect(300), drag: nil, at: 0)
        advance(sim, from: 0, duration: peakTime)
        sim.update(target: rect(0), drag: nil, at: peakTime)
        advance(sim, from: peakTime, duration: 1.5)
        XCTAssertTrue(sim.isSettled)
    }

    func testSizeOnlyUpdateDoesNotWake() {
        let sim = LiquidPillSim()
        sim.update(target: rect(0), drag: nil, at: 0)
        let resized = rect(-12, width: 120)
        sim.update(target: resized, drag: nil, at: 1)
        XCTAssertTrue(sim.isSettled)
        XCTAssertEqual(sim.shape.minX, resized.minX)
        XCTAssertEqual(sim.shape.maxX, resized.maxX)
    }

    func testHiddenFlightSnapsToCurrentSelection() {
        let sim = LiquidPillSim()
        sim.update(target: rect(0), drag: nil, at: 0)
        sim.update(target: rect(300), drag: nil, at: 0)
        advance(sim, from: 0, duration: 0.1)
        sim.snap(to: rect(150), at: 2)
        XCTAssertTrue(sim.isSettled)
        XCTAssertEqual(sim.shape.minX, 150)
        XCTAssertEqual(sim.shape.maxX, 246)
        XCTAssertEqual(sim.shape.squash, 0)
        XCTAssertEqual(sim.shape.pinch, 0)
        XCTAssertEqual(sim.shape.orb, 0)
        sim.update(target: rect(300), drag: nil, at: 2)
        XCTAssertFalse(sim.isSettled)
        advance(sim, from: 2, duration: 1.5)
        XCTAssertTrue(sim.isSettled)
    }

    func testSingleMoveContractsToCircleThenBlooms() {
        let sim = LiquidPillSim()
        sim.update(target: rect(0), drag: nil, at: 0)
        sim.update(target: rect(300), drag: nil, at: 0)

        var minAspectRatio = CGFloat.greatestFiniteMagnitude
        var maxOrb: CGFloat = 0
        for frame in 1...120 {
            sim.advance(to: Double(frame) / 120)
            let shape = sim.shape
            let width = shape.maxX - shape.minX
            XCTAssertEqual(shape.pinch, 0)
            XCTAssertEqual(shape.squash, 0)
            XCTAssertGreaterThanOrEqual(width + 1e-6, shape.height)
            minAspectRatio = min(minAspectRatio, width / shape.height)
            maxOrb = max(maxOrb, shape.orb)
        }

        // Reaches a near-1:1 circle/sphere in transit, then settles cleanly at target pill dimensions.
        XCTAssertLessThan(minAspectRatio, 1.1)
        XCTAssertGreaterThan(maxOrb, 0.9)
        XCTAssertTrue(sim.isSettled)
        XCTAssertEqual(sim.shape.minX, 300.0, accuracy: 1e-6)
        XCTAssertEqual(sim.shape.maxX, 396.0, accuracy: 1e-6)
        XCTAssertEqual(sim.shape.orb, 0.0, accuracy: 1e-6)
    }

    func testDragContractsIntoSphereAndBloomsOnRelease() {
        let sim = LiquidPillSim()
        let first = rect(0, width: 180)
        let second = rect(182, width: 180)
        sim.update(target: first, drag: nil, at: 0)

        // Drag smoothly from first tab toward second tab.
        for frame in 1...15 {
            let t = Double(frame) / 120
            let dragX = first.midX + (second.midX - first.midX) * CGFloat(frame) / 15
            let nearest = dragX < (first.midX + second.midX) / 2 ? first : second
            sim.update(target: first, drag: (center: dragX, option: nearest), at: t)
            sim.advance(to: t)
        }
        let midDragWidth = sim.shape.maxX - sim.shape.minX
        XCTAssertLessThan(midDragWidth, first.width * 0.5)
        XCTAssertGreaterThan(sim.shape.orb, 0.5)

        // Release on second tab and verify smooth bloom to full tab width.
        sim.update(target: second, drag: nil, at: 16.0 / 120)
        advance(sim, from: 16.0 / 120, duration: 1.5)
        XCTAssertTrue(sim.isSettled)
        XCTAssertEqual(sim.shape.minX, second.minX, accuracy: 1e-6)
        XCTAssertEqual(sim.shape.maxX, second.maxX, accuracy: 1e-6)
        XCTAssertEqual(sim.shape.orb, 0, accuracy: 1e-6)
    }

    func testDirectionalFillStartsFromIncomingSide() {
        let left = rect(0, width: 200)
        let right = rect(202, width: 200)

        // Left -> Right: left edge lands at right.minX while right edge fills rightward.
        let simRight = LiquidPillSim()
        simRight.update(target: left, drag: nil, at: 0)
        simRight.update(target: right, drag: nil, at: 0)
        advance(simRight, from: 0, duration: 0.22)
        let midRight = simRight.shape
        XCTAssertLessThan(abs(midRight.minX - right.minX), 15)
        XCTAssertGreaterThan(right.maxX - midRight.maxX, 30)

        // Right -> Left: right edge lands at left.maxX while left edge fills leftward.
        let simLeft = LiquidPillSim()
        simLeft.update(target: right, drag: nil, at: 0)
        simLeft.update(target: left, drag: nil, at: 0)
        advance(simLeft, from: 0, duration: 0.22)
        let midLeft = simLeft.shape
        XCTAssertLessThan(abs(midLeft.maxX - left.maxX), 15)
        XCTAssertGreaterThan(midLeft.minX - left.minX, 30)
    }

    func testLeadingEdgeMovesForwardWhileGatheringIntoSphere() {
        let left = rect(0, width: 220)
        let right = rect(222, width: 220)
        let sim = LiquidPillSim()
        sim.update(target: left, drag: nil, at: 0)
        sim.update(target: right, drag: nil, at: 0)

        var minWidth = CGFloat.greatestFiniteMagnitude
        for frame in 1...60 {
            sim.advance(to: Double(frame) / 120)
            let shape = sim.shape
            // Right (leading) edge must never retreat behind its starting position (220).
            XCTAssertGreaterThanOrEqual(shape.maxX, left.maxX - 0.5)
            minWidth = min(minWidth, shape.maxX - shape.minX)
        }
        // Still gathers into a compact sphere/circle in transit.
        XCTAssertLessThan(minWidth, 40)
    }
}
