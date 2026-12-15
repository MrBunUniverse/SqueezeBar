import XCTest
@testable import SqueezeBar

final class DestinationNamingTests: XCTestCase {
    private var dir: URL!

    override func setUpWithError() throws {
        dir = FileManager.default.temporaryDirectory.appendingPathComponent("sb-naming-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
    }

    override func tearDownWithError() throws {
        try? FileManager.default.removeItem(at: dir)
    }

    func testPlainNameGetsSuffix() {
        let src = dir.appendingPathComponent("clip.mp4")
        let out = MediaCompressionEngine.uniqueDestinationURL(folder: dir, baseName: "clip", suffix: "_min", extension: "mp4", sourceURL: src)
        XCTAssertEqual(out.lastPathComponent, "clip_min.mp4")
    }

    func testExistingFileIsNotOverwritten() throws {
        let src = dir.appendingPathComponent("clip.mp4")
        try Data().write(to: dir.appendingPathComponent("clip_min.mp4"))
        let out = MediaCompressionEngine.uniqueDestinationURL(folder: dir, baseName: "clip", suffix: "_min", extension: "mp4", sourceURL: src)
        XCTAssertEqual(out.lastPathComponent, "clip_min (1).mp4")
    }

    func testReservedPathIsSkipped() {
        let src = dir.appendingPathComponent("clip.mp4")
        let reserved = dir.appendingPathComponent("clip_min.mp4").path
        let out = MediaCompressionEngine.uniqueDestinationURL(folder: dir, baseName: "clip", suffix: "_min", extension: "mp4", sourceURL: src, reservedPaths: [reserved])
        XCTAssertEqual(out.lastPathComponent, "clip_min (1).mp4")
    }

    /// Regression: an empty-looking suffix used to return the source path itself.
    func testDestinationNeverEqualsSource() throws {
        let src = dir.appendingPathComponent("clip.mp4")
        try Data().write(to: src)
        let out = MediaCompressionEngine.uniqueDestinationURL(folder: dir, baseName: "clip", suffix: "", extension: "mp4", sourceURL: src)
        XCTAssertNotEqual(out.standardizedFileURL.path, src.standardizedFileURL.path)
        XCTAssertEqual(out.lastPathComponent, "clip (1).mp4")
    }

    func testTypedNamePartsCannotLeaveTheFolder() {
        XCTAssertEqual(MediaCompressionEngine.outputSuffix("/../../x"), "....x")
        XCTAssertEqual(MediaCompressionEngine.outputSuffix("a:b\n"), "ab")
        XCTAssertEqual(MediaCompressionEngine.outputSuffix("//"), "_min")
        let out = MediaCompressionEngine.uniqueDestinationURL(folder: dir, baseName: "clip", suffix: MediaCompressionEngine.outputSuffix("/../../x"), extension: "mp4", sourceURL: dir.appendingPathComponent("clip.mp4"))
        XCTAssertEqual(out.deletingLastPathComponent().standardizedFileURL, dir.standardizedFileURL)
    }

    func testWatchFolderSuffixSkip() {
        XCTAssertTrue(FolderWatchService.shouldSkip(fileName: "photo_min (1).jpg", suffix: "_min"))
        XCTAssertTrue(FolderWatchService.shouldSkip(fileName: "photo_small (23).jpg", suffix: "_small"))
        XCTAssertTrue(FolderWatchService.shouldSkip(fileName: "photo_min (2).jpg", suffix: "_small"))
        XCTAssertFalse(FolderWatchService.shouldSkip(fileName: "photo_min (notes).jpg", suffix: "_min"))
        XCTAssertFalse(FolderWatchService.shouldSkip(fileName: "photo_min (0).jpg", suffix: "_min"))
        XCTAssertFalse(FolderWatchService.shouldSkip(fileName: "admin_minutes.pdf", suffix: "_min"))
        XCTAssertTrue(FolderWatchService.shouldSkip(fileName: "photo_min.jpg", suffix: "_min"))
        XCTAssertTrue(FolderWatchService.shouldSkip(fileName: ".DS_Store", suffix: "_min"))
        XCTAssertTrue(FolderWatchService.shouldSkip(fileName: "clipboard_123.png", suffix: "_min"))
    }

    func testVideoCompressorRefusesToOverwriteSource() async throws {
        let src = dir.appendingPathComponent("clip.mp4")
        let payload = Data("original".utf8)
        try payload.write(to: src)
        let config = await MainActor.run { AppState.shared.currentConfiguration() }
        do {
            try await HardwareVideoCompressor().compressVideo(from: src, to: src, config: config)
            XCTFail("expected an error")
        } catch {}
        XCTAssertEqual(try Data(contentsOf: src), payload)
    }

    func testAudioCompressorRefusesToOverwriteSource() async throws {
        let src = dir.appendingPathComponent("clip.m4a")
        let payload = Data("original".utf8)
        try payload.write(to: src)
        let config = await MainActor.run { AppState.shared.currentConfiguration() }
        do {
            try await HardwareAudioCompressor().compressAudio(from: src, to: src, config: config)
            XCTFail("expected an error")
        } catch {}
        XCTAssertEqual(try Data(contentsOf: src), payload)
    }
}

@MainActor
final class BatchRenameTests: XCTestCase {
    private var dir: URL!
    private let historyKey = "squeezebar.historyList"
    private var savedHistory: Data?
    private var savedResults: [CompressionResult] = []

    override func setUpWithError() throws {
        dir = FileManager.default.temporaryDirectory.appendingPathComponent("sb-rename-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        savedHistory = UserDefaults.standard.data(forKey: historyKey)
        savedResults = AppState.shared.recentResults
    }

    override func tearDownWithError() throws {
        try? FileManager.default.removeItem(at: dir)
        AppState.shared.recentResults = savedResults
        if let savedHistory { UserDefaults.standard.set(savedHistory, forKey: historyKey) }
        else { UserDefaults.standard.removeObject(forKey: historyKey) }
    }

    private func makeResult(_ name: String) throws -> CompressionResult {
        let url = dir.appendingPathComponent(name)
        try Data(name.utf8).write(to: url)
        return CompressionResult(originalURL: url, outputURL: url, originalSize: 10, compressedSize: 5, duration: 0, mediaType: .image)
    }

    func testRenameMovesFileAndUpdatesHistory() throws {
        let r = try makeResult("a_min.jpg")
        AppState.shared.recentResults = [r]
        AppState.shared.batchRenameResults(ids: [r.id], pattern: "Trip_#")
        let new = dir.appendingPathComponent("Trip_1.jpg")
        XCTAssertEqual(AppState.shared.recentResults[0].outputURL, new)
        XCTAssertTrue(FileManager.default.fileExists(atPath: new.path))
        XCTAssertFalse(FileManager.default.fileExists(atPath: dir.appendingPathComponent("a_min.jpg").path))
    }

    func testRenamePatternCannotLeaveTheFolder() throws {
        let r = try makeResult("a_min.jpg")
        AppState.shared.recentResults = [r]
        AppState.shared.batchRenameResults(ids: [r.id], pattern: "../../Trip_#")
        XCTAssertEqual(AppState.shared.recentResults[0].outputURL, dir.appendingPathComponent("....Trip_1.jpg"))
        AppState.shared.batchRenameResults(ids: [r.id], pattern: "..")
        XCTAssertEqual(AppState.shared.recentResults[0].outputURL, dir.appendingPathComponent("....Trip_1.jpg"))
    }

    func testRenameDoesNotOverwriteExistingFileAndKeepsHistoryValid() throws {
        let r = try makeResult("a_min.jpg")
        let blocker = dir.appendingPathComponent("Trip_1.jpg")
        try Data("keep me".utf8).write(to: blocker)
        AppState.shared.recentResults = [r]
        AppState.shared.batchRenameResults(ids: [r.id], pattern: "Trip_#")
        XCTAssertEqual(try Data(contentsOf: blocker), Data("keep me".utf8))
        XCTAssertEqual(AppState.shared.recentResults[0].outputURL, r.outputURL)
        XCTAssertTrue(FileManager.default.fileExists(atPath: r.outputURL.path))
    }

    func testLargerOrEqualOutputDecisionAndLifecycle() {
        XCTAssertTrue(MediaCompressionEngine.didSaveBytes(originalSize: 1000, compressedSize: 999))
        XCTAssertFalse(MediaCompressionEngine.didSaveBytes(originalSize: 1000, compressedSize: 1000))
        XCTAssertFalse(MediaCompressionEngine.didSaveBytes(originalSize: 1000, compressedSize: 1200))
        XCTAssertFalse(MediaCompressionEngine.didSaveBytes(originalSize: 1000, compressedSize: 0))

        let state = AppState.shared
        let savedJobs = state.activeJobs
        let savedFailures = state.failedJobs
        let initialCount = state.recentResults.count
        defer {
            state.jobs.activeJobs = savedJobs
            state.failedJobs = savedFailures
        }

        let jobId = UUID()
        let url = dir.appendingPathComponent("small.jpg")
        state.addJob(CompressionJob(id: jobId, fileURL: url, mediaType: .image))
        state.finishJob(id: jobId, result: nil, error: nil, statusOverride: String(localized: "Already optimized"))

        let finished = state.activeJobs.first { $0.id == jobId }
        XCTAssertEqual(finished?.isFinished, true)
        XCTAssertNil(finished?.error)
        XCTAssertEqual(finished?.statusText, String(localized: "Already optimized"))
        XCTAssertEqual(state.recentResults.count, initialCount)
        XCTAssertEqual(state.failedJobs.count, savedFailures.count)

        // Cancelling an already-finished job is a no-op and does not overwrite its status or leak a cancelled JobControl.
        state.cancelJob(id: jobId)
        XCTAssertNil(state.activeJobs.first { $0.id == jobId }?.error)
        XCTAssertEqual(state.activeJobs.first { $0.id == jobId }?.statusText, String(localized: "Already optimized"))
        XCTAssertFalse(JobControlRegistry.shared.control(for: jobId).isCancelled)
        JobControlRegistry.shared.remove(jobId)
    }
}
