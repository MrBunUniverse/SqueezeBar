import XCTest
@testable import SqueezeBar

@MainActor
final class ProfileTests: XCTestCase {
    func testProfileCreateSelectUpdateRenameDelete() {
        let state = AppState.shared
        let prevProfiles = state.profiles
        let prevActive = state.activeProfileId
        let prevQuality = state.imageQualitySlider
        let prevScale = state.imageResolutionScale
        defer {
            state.profiles = prevProfiles
            state.activeProfileId = prevActive
            state.imageQualitySlider = prevQuality
            state.imageResolutionScale = prevScale
        }

        state.imageQualitySlider = 0.65
        state.imageResolutionScale = 0.50
        let created = state.saveNewProfile(name: "Test Web")
        XCTAssertEqual(created.name, "Test Web")
        XCTAssertEqual(state.activeProfile?.id, created.id)
        XCTAssertFalse(state.hasUnsavedProfileChanges)
        XCTAssertEqual(state.currentConfiguration().targetSizeMode, .off)

        state.imageQualitySlider = 0.85
        XCTAssertTrue(state.hasUnsavedProfileChanges)

        state.updateActiveProfile()
        XCTAssertFalse(state.hasUnsavedProfileChanges)
        XCTAssertEqual(state.activeProfile?.imageQuality ?? 0, 0.85, accuracy: 0.001)

        state.renameProfile(id: created.id, to: "Renamed Web")
        XCTAssertEqual(state.activeProfile?.name, "Renamed Web")

        state.imageQualitySlider = 0.40
        state.selectProfile(created.id)
        XCTAssertEqual(state.imageQualitySlider, 0.85, accuracy: 0.001)

        state.deleteProfile(id: created.id)
        XCTAssertFalse(state.profiles.contains(where: { $0.id == created.id }))
    }
}
