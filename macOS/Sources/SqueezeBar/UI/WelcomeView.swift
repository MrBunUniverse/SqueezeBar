import SwiftUI
import AppKit

@MainActor
public final class WelcomeWindowController: NSObject, NSWindowDelegate, ObservableObject {
    public static let shared = WelcomeWindowController()
    private static let bookmarkKey = "squeezebar.fileAccessBookmark"
    public static let completedKey = "hasCompletedWelcome_v1"

    @Published private(set) var authorizedFolder: URL?
    @Published private(set) var isRequesting = false
    @Published private(set) var accessError: String?
    private var window: NSWindow?
    private var isSecurityScoped = false

    private override init() {
        super.init()
        guard let data = UserDefaults.standard.data(forKey: Self.bookmarkKey) else { return }
        do {
            var stale = false
            let url = try URL(resolvingBookmarkData: data, options: [.withSecurityScope, .withoutUI], bookmarkDataIsStale: &stale)
            try activate(url)
            if stale { try saveBookmark(url) }
        } catch {
            revokeAccess()
            accessError = String(localized: "Choose the folder again to restore file access.")
        }
    }

    public func show() {
        if let window {
            window.makeKeyAndOrderFront(nil)
            NSApp.activate(ignoringOtherApps: true)
            return
        }
        let view = WelcomeView(controller: self)
        let win = NSWindow(
            contentRect: NSRect(x: 0, y: 0, width: 540, height: 472),
            styleMask: [.titled, .closable, .fullSizeContentView],
            backing: .buffered,
            defer: false
        )
        win.title = String(localized: "Welcome to SqueezeBar")
        win.titlebarAppearsTransparent = true
        win.titleVisibility = .hidden
        win.isMovableByWindowBackground = true
        win.isOpaque = false
        win.backgroundColor = .clear
        win.hasShadow = false
        win.standardWindowButton(.closeButton)?.isHidden = true
        win.standardWindowButton(.miniaturizeButton)?.isHidden = true
        win.standardWindowButton(.zoomButton)?.isHidden = true
        win.contentView = NSHostingView(rootView: view)
        win.delegate = self
        win.center()
        win.isReleasedWhenClosed = false
        window = win
        win.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)
    }

    func setFileAccess(_ enabled: Bool) {
        accessError = nil
        guard enabled else {
            revokeAccess()
            return
        }
        guard let window, !isRequesting else { return }
        let panel = NSOpenPanel()
        panel.canChooseFiles = false
        panel.canChooseDirectories = true
        panel.allowsMultipleSelection = false
        panel.prompt = String(localized: "Allow Folder Access")
        panel.message = String(localized: "Choose the folder SqueezeBar can read and write.")
        isRequesting = true
        panel.beginSheetModal(for: window) { [weak self] response in
            guard let self else { return }
            self.isRequesting = false
            guard response == .OK, let url = panel.url else { return }
            do {
                try self.activate(url)
                try self.saveBookmark(url)
            } catch {
                self.revokeAccess()
                self.accessError = String(localized: "Couldn’t access that folder. Please choose another folder.")
            }
        }
    }

    private func activate(_ url: URL) throws {
        let scoped = url.startAccessingSecurityScopedResource()
        do {
            guard try url.checkResourceIsReachable(),
                  FileManager.default.isReadableFile(atPath: url.path) else {
                throw CocoaError(.fileReadNoPermission)
            }
        } catch {
            if scoped { url.stopAccessingSecurityScopedResource() }
            throw error
        }
        authorizedFolder = url
        isSecurityScoped = scoped
    }

    private func saveBookmark(_ url: URL) throws {
        let data = try url.bookmarkData(options: .withSecurityScope, includingResourceValuesForKeys: nil, relativeTo: nil)
        UserDefaults.standard.set(data, forKey: Self.bookmarkKey)
    }

    private func revokeAccess() {
        if isSecurityScoped { authorizedFolder?.stopAccessingSecurityScopedResource() }
        authorizedFolder = nil
        isSecurityScoped = false
        UserDefaults.standard.removeObject(forKey: Self.bookmarkKey)
    }

    func completeWelcome() {
        UserDefaults.standard.set(true, forKey: Self.completedKey)
        window?.close()
        StatusBarController.sharedInstance?.showPopover(sender: nil)
    }

    public func windowWillClose(_ notification: Notification) {
        window = nil
    }
}

private struct WelcomeView: View {
    @ObservedObject var controller: WelcomeWindowController
    @ObservedObject private var appState = AppState.shared
    @Environment(\.accessibilityReduceTransparency) private var reduceTransparency
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @Namespace private var logoNamespace

    private enum Stage {
        case building
        case card
    }

    @State private var stage: Stage = .building
    /// Per-pill liquid fill progress indexed from bottom (0 = bottom bar) to top (4 = top bar).
    @State private var barFills: [Double] = Array(repeating: 0, count: SqueezeClampShape.barCount)
    @State private var cardContentVisible: Bool = false

    private var overallFill: Double {
        barFills.reduce(0, +) / Double(SqueezeClampShape.barCount)
    }

    private let shape = RoundedRectangle(cornerRadius: 24, style: .continuous)
    private let frostGradient = LinearGradient(
        stops: [.init(color: .white.opacity(0.10), location: 0), .init(color: .white.opacity(0.55), location: 0.45), .init(color: .white, location: 1)],
        startPoint: .top,
        endPoint: .bottom
    )

    var body: some View {
        ZStack {
            // Card glass background fades in gently as the logo glides into the header.
            cardBackground
                .opacity(stage == .card ? 1 : 0)
                .scaleEffect(stage == .card ? 1.0 : 0.96)

            if stage == .building {
                // Stage 1: Large centered logo revealed purely by liquid flow (no outline), bottom to top.
                VStack(spacing: 16) {
                    animatedLogoMark
                        .matchedGeometryEffect(id: "welcomeLogo", in: logoNamespace)
                        .frame(width: 126, height: 150)
                        .shadow(color: appState.accentColor.opacity(0.26 * overallFill), radius: 28, y: 10)
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity)
            } else {
                // Stage 2: Transformed Welcome card with shrunken logo in header + file access card.
                VStack(alignment: .leading, spacing: 20) {
                    HStack(alignment: .center, spacing: 10) {
                        animatedLogoMark
                            .matchedGeometryEffect(id: "welcomeLogo", in: logoNamespace)
                            .frame(width: 28, height: 34)

                        Text("SqueezeBar")
                            .font(.system(size: 16, weight: .bold, design: .rounded))
                            .foregroundStyle(.white.opacity(0.92))
                            .opacity(cardContentVisible ? 1 : 0)

                        Spacer()
                    }

                    VStack(alignment: .leading, spacing: 5) {
                        Text("Welcome to SqueezeBar")
                            .font(.system(size: 26, weight: .bold, design: .rounded))
                        Text("Make photos, videos, audio and PDFs smaller — right from your menu bar.")
                            .font(.system(size: 12.5, design: .rounded))
                            .foregroundStyle(.secondary)
                            .fixedSize(horizontal: false, vertical: true)
                    }
                    .opacity(cardContentVisible ? 1 : 0)
                    .offset(y: cardContentVisible ? 0 : 8)

                    VStack(alignment: .leading, spacing: 11) {
                        welcomeFeatureRow(
                            icon: "arrow.down.circle.fill",
                            title: "Drop anywhere",
                            detail: "Menu bar, floating DropBall, Finder quick action, or clipboard ⌘V."
                        )
                        welcomeFeatureRow(
                            icon: "slider.horizontal.3",
                            title: "Your profiles, your quality",
                            detail: "Switch between saved compression profiles for images, video, audio and PDFs."
                        )
                        welcomeFeatureRow(
                            icon: "lock.shield.fill",
                            title: "100% on-device",
                            detail: "Files never leave your Mac. No accounts, no uploads, no tracking."
                        )
                    }
                    .opacity(cardContentVisible ? 1 : 0)
                    .offset(y: cardContentVisible ? 0 : 10)

                    VStack(alignment: .leading, spacing: 7) {
                        HStack {
                            Label("Read & Write Access", systemImage: "folder.badge.plus")
                                .font(.system(size: 13, weight: .semibold, design: .rounded))
                            Spacer()
                            Toggle("File access", isOn: Binding(
                                get: { controller.authorizedFolder != nil },
                                set: { controller.setFileAccess($0) }
                            ))
                            .labelsHidden()
                            .toggleStyle(.switch)
                            .tint(appState.accentColor)
                            .disabled(controller.isRequesting)
                            .accessibilityLabel("File access")
                            .accessibilityHint("Choose a folder to enable read and write access. Turn off to forget this folder authorization.")
                        }

                        (controller.authorizedFolder.map { Text(verbatim: $0.path) } ?? Text("Optionally authorize a folder (like Desktop or Downloads) to save copies next to originals."))
                            .font(.system(size: 11, design: .rounded))
                            .foregroundStyle(.secondary)
                            .lineLimit(2)
                            .truncationMode(.middle)
                        if let error = controller.accessError {
                            Text(error)
                                .font(.system(size: 11, design: .rounded))
                                .foregroundStyle(.orange)
                        }
                    }
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .padding(14)
                    .background(.white.opacity(0.06), in: RoundedRectangle(cornerRadius: 14, style: .continuous))
                    .overlay(
                        RoundedRectangle(cornerRadius: 14, style: .continuous)
                            .strokeBorder(.white.opacity(0.08), lineWidth: 0.5)
                    )
                    .opacity(cardContentVisible ? 1 : 0)
                    .offset(y: cardContentVisible ? 0 : 12)

                    Spacer(minLength: 0)

                    HStack {
                        Text("You can also choose or drop files anytime.")
                            .font(.system(size: 11, design: .rounded))
                            .foregroundStyle(.secondary)
                        Spacer()
                        Button("Get Started", action: controller.completeWelcome)
                            .buttonStyle(.borderedProminent)
                            .tint(appState.accentColor)
                            .font(.system(size: 13, weight: .semibold, design: .rounded))
                            .keyboardShortcut(.defaultAction)
                            .disabled(controller.isRequesting)
                    }
                    .opacity(cardContentVisible ? 1 : 0)
                }
                .padding(.horizontal, 30)
                .padding(.top, 28)
                .padding(.bottom, 22)
            }
        }
        .frame(width: 540, height: 472)
        .foregroundStyle(.white)
        .preferredColorScheme(.dark)
        .task {
            await runIntroSequence()
        }
    }

    /// Five-pill S mark where each pill fills with the app's liquid meniscus animation,
    /// alternating Left→Right and Right→Left from bottom (bar 4) up to top (bar 0).
    private var animatedLogoMark: some View {
        GeometryReader { proxy in
            let rect = CGRect(origin: .zero, size: proxy.size)
            let clamp = SqueezeClampShape()
            ZStack(alignment: .topLeading) {
                ForEach(0..<SqueezeClampShape.barCount, id: \.self) { index in
                    // Bottom bar (index 4) is step 0 (L→R), index 3 is step 1 (R→L), etc.
                    let bottomOrder = (SqueezeClampShape.barCount - 1) - index
                    let barFrame = clamp.barRect(index, in: rect)
                    let pillRadius = barFrame.height / 2
                    let progress = barFills[bottomOrder]
                    let isRightToLeft = (bottomOrder % 2 == 1)

                    WelcomeLiquidPill(
                        progress: progress,
                        accentColor: appState.accentColor,
                        cornerRadius: pillRadius,
                        rightToLeft: isRightToLeft,
                        isExpanded: stage == .building
                    )
                    .frame(width: barFrame.width, height: barFrame.height)
                    .position(x: barFrame.midX, y: barFrame.midY)
                }
            }
        }
    }

    @ViewBuilder
    private var cardBackground: some View {
        ZStack {
            if reduceTransparency {
                shape.fill(Color(nsColor: .windowBackgroundColor))
            } else {
                // Full-surface frosted material (unmasked at the top) + deep dark glass scrim
                // so text stays crisp over busy windows underneath.
                shape.fill(.ultraThickMaterial)
                Color.clear
                    .glassEffect(.regular.tint(.black.opacity(0.36)), in: shape)
                shape.fill(LinearGradient(
                    stops: [
                        .init(color: Color(red: 0.08, green: 0.09, blue: 0.11).opacity(0.74), location: 0),
                        .init(color: Color(red: 0.06, green: 0.07, blue: 0.09).opacity(0.84), location: 0.55),
                        .init(color: Color(red: 0.05, green: 0.06, blue: 0.08).opacity(0.90), location: 1)
                    ],
                    startPoint: .top,
                    endPoint: .bottom
                ))
                // Quiet night sky (whisper-subtle crescent moon + twinkling micro-stars) in the upper-right.
                QuietNightSkyLayer(accentColor: appState.accentColor)
                    .allowsHitTesting(false)
            }
        }
        .clipShape(shape)
        .overlay {
            shape.strokeBorder(LinearGradient(
                colors: [.white.opacity(0.28), .white.opacity(0.08)],
                startPoint: .top,
                endPoint: .bottom
            ), lineWidth: 0.8)
        }
        .shadow(color: .black.opacity(0.45), radius: 28, y: 12)
    }

    private func welcomeFeatureRow(icon: String, title: LocalizedStringKey, detail: LocalizedStringKey) -> some View {
        HStack(alignment: .top, spacing: 12) {
            ZStack {
                RoundedRectangle(cornerRadius: 9, style: .continuous)
                    .fill(appState.accentColor.opacity(0.16))
                    .frame(width: 30, height: 30)
                Image(systemName: icon)
                    .font(.system(size: 13.5, weight: .semibold, design: .rounded))
                    .foregroundStyle(appState.accentColor)
            }
            VStack(alignment: .leading, spacing: 2) {
                Text(title)
                    .font(.system(size: 13, weight: .semibold, design: .rounded))
                    .foregroundStyle(.white)
                Text(detail)
                    .font(.system(size: 11.5, design: .rounded))
                    .foregroundStyle(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
    }

    @MainActor
    private func runIntroSequence() async {
        if reduceMotion {
            barFills = Array(repeating: 1.0, count: SqueezeClampShape.barCount)
            stage = .card
            cardContentVisible = true
            return
        }

        // Reset cleanly before building.
        stage = .building
        barFills = Array(repeating: 0, count: SqueezeClampShape.barCount)
        cardContentVisible = false

        try? await Task.sleep(nanoseconds: 160_000_000)
        guard !Task.isCancelled else { return }

        // 1. Reveal each pill from bottom to top (L→R, R→L, L→R, R→L, L→R) with smooth eased liquid flow, no outline.
        let pillDurationsMs: [UInt64] = [300, 195, 320, 195, 300]
        let stepsPerPill = 14
        for bottomOrder in 0..<SqueezeClampShape.barCount {
            let stepNs = (pillDurationsMs[bottomOrder] * 1_000_000) / UInt64(stepsPerPill)
            for s in 1...stepsPerPill {
                let t = Double(s) / Double(stepsPerPill)
                // Quintic smoothstep for an unhurried, silky ease-in and ease-out.
                let eased = t * t * t * (t * (t * 6 - 15) + 10)
                barFills[bottomOrder] = eased
                try? await Task.sleep(nanoseconds: stepNs)
                guard !Task.isCancelled else { return }
            }
            barFills[bottomOrder] = 1.0
        }

        // 2. Brief calm pause, then smoothly place the logo into the card header with zero bounce.
        try? await Task.sleep(nanoseconds: 240_000_000)
        guard !Task.isCancelled else { return }
        withAnimation(.timingCurve(0.4, 0.0, 0.2, 1.0, duration: 0.72)) {
            stage = .card
        }

        try? await Task.sleep(nanoseconds: 260_000_000)
        guard !Task.isCancelled else { return }
        withAnimation(.timingCurve(0.22, 1.0, 0.36, 1.0, duration: 0.45)) {
            cardContentVisible = true
        }
    }
}

/// Single pill bar of the SqueezeBar logo revealed purely by the app's liquid meniscus animation (no outline).
private struct WelcomeLiquidPill: View {
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    let progress: Double
    let accentColor: Color
    let cornerRadius: CGFloat
    let rightToLeft: Bool
    let isExpanded: Bool

    var body: some View {
        let clamped = min(max(progress, 0), 1)
        let bulge: CGFloat = isExpanded ? max(5, cornerRadius * 0.85) : 0
        let leadBulge: CGFloat = isExpanded ? max(7, cornerRadius * 1.15) : 0
        let startFade = min(1, max(0, clamped / 0.06))
        let endFade = min(1, max(0, (1 - clamped) / 0.08))
        let meniscusVisibility = startFade * endFade

        // Pure liquid reveal — no empty pill outline/cavity before the flow arrives.
        ZStack {
            LiquidProgressShape(progress: CGFloat(clamped), cornerRadius: cornerRadius, maxBulge: leadBulge)
                .fill(
                    LinearGradient(
                        colors: [accentColor.opacity(0.22), accentColor.opacity(0.50)],
                        startPoint: .leading,
                        endPoint: .trailing
                    )
                )
                .animation(LiquidProgressMotion.animation(LiquidProgressMotion.leadSpring, reduceMotion: reduceMotion), value: clamped)

            LiquidProgressShape(progress: CGFloat(clamped), cornerRadius: cornerRadius, maxBulge: bulge)
                .fill(
                    LinearGradient(
                        colors: [
                            Color.white.opacity(0.26).mix(with: accentColor, by: 0.74),
                            accentColor.mix(with: .white, by: 0.16)
                        ],
                        startPoint: .leading,
                        endPoint: .trailing
                    )
                )
                .overlay(
                    LinearGradient(
                        colors: [.white.opacity(0.30), .clear],
                        startPoint: .top,
                        endPoint: .bottom
                    )
                    .mask(LiquidProgressShape(progress: CGFloat(clamped), cornerRadius: cornerRadius, maxBulge: bulge))
                )
                .animation(LiquidProgressMotion.animation(LiquidProgressMotion.bodySpring, reduceMotion: reduceMotion), value: clamped)

            LiquidProgressMeniscusShape(progress: CGFloat(clamped), maxBulge: bulge)
                .stroke(
                    LinearGradient(
                        colors: [.white.opacity(0.12), .white.opacity(0.85), .white.opacity(0.12)],
                        startPoint: .top,
                        endPoint: .bottom
                    ),
                    style: StrokeStyle(lineWidth: 1.4, lineCap: .round)
                )
                .opacity(meniscusVisibility)
                .animation(LiquidProgressMotion.animation(LiquidProgressMotion.bodySpring, reduceMotion: reduceMotion), value: clamped)
        }
        .scaleEffect(x: rightToLeft ? -1 : 1, y: 1)
        .clipShape(Capsule())
    }
}

/// Deep, smooth midnight sky: crescent moon and two parallax layers of micro-stars
/// drifting gently from right to left in a seamless continuous loop.
private struct QuietNightSkyLayer: View {
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    let accentColor: Color

    private struct StarSpec {
        let baseX: Double   // 0...1 starting offset along the horizontal loop
        let y: CGFloat      // 0...1 vertical position in the upper sky
        let size: CGFloat
        let phase: Double
        let twinkleSpeed: Double
        let speed: Double   // normalized width/sec (right -> left)
    }

    private static let stars: [StarSpec] = [
        StarSpec(baseX: 0.12, y: 0.10, size: 4.5, phase: 0.2, twinkleSpeed: 0.70, speed: 0.016),
        StarSpec(baseX: 0.26, y: 0.21, size: 3.2, phase: 1.5, twinkleSpeed: 0.95, speed: 0.011),
        StarSpec(baseX: 0.38, y: 0.07, size: 4.0, phase: 2.8, twinkleSpeed: 0.65, speed: 0.015),
        StarSpec(baseX: 0.52, y: 0.17, size: 2.8, phase: 4.1, twinkleSpeed: 1.05, speed: 0.010),
        StarSpec(baseX: 0.64, y: 0.28, size: 3.6, phase: 0.9, twinkleSpeed: 0.80, speed: 0.014),
        StarSpec(baseX: 0.74, y: 0.11, size: 5.0, phase: 2.2, twinkleSpeed: 0.60, speed: 0.018),
        StarSpec(baseX: 0.85, y: 0.23, size: 3.0, phase: 3.6, twinkleSpeed: 0.90, speed: 0.012),
        StarSpec(baseX: 0.94, y: 0.14, size: 4.2, phase: 5.0, twinkleSpeed: 0.75, speed: 0.016),
        StarSpec(baseX: 0.45, y: 0.30, size: 2.5, phase: 1.9, twinkleSpeed: 0.85, speed: 0.009),
        StarSpec(baseX: 0.19, y: 0.15, size: 2.6, phase: 3.1, twinkleSpeed: 1.10, speed: 0.013)
    ]

    /// Smooth 0→1→0 envelope so elements fade in softly on the right and out softly on the left.
    private static func horizontalFade(_ x: Double) -> Double {
        let fadeIn = min(1.0, max(0.0, (1.06 - x) / 0.18))
        let fadeOut = min(1.0, max(0.0, (x - 0.18) / 0.26))
        let sIn = fadeIn * fadeIn * (3 - 2 * fadeIn)
        let sOut = fadeOut * fadeOut * (3 - 2 * fadeOut)
        return sIn * sOut
    }

    var body: some View {
        TimelineView(.animation(paused: reduceMotion)) { timeline in
            let t = reduceMotion ? 0.0 : timeline.date.timeIntervalSinceReferenceDate

            // Moon drifts very gently right -> left across [0.18 ... 1.06] and loops smoothly (~58s cycle).
            let moonSpan = 0.88
            let moonRaw = (0.74 - t * 0.015).truncatingRemainder(dividingBy: 1.0)
            let moonNorm = moonRaw < 0 ? moonRaw + 1.0 : moonRaw
            let moonX = 0.18 + moonNorm * moonSpan
            let moonY = 0.165 - 0.028 * sin(moonNorm * .pi)
            let moonFade = Self.horizontalFade(moonX)
            let haloBreath = 0.92 + 0.08 * sin(t * 0.28)

            GeometryReader { proxy in
                let w = proxy.size.width
                let h = proxy.size.height
                ZStack {
                    // Wide, darker midnight-sky gradient sweeping gently across the upper half.
                    LinearGradient(
                        stops: [
                            .init(color: Color(red: 0.02, green: 0.03, blue: 0.07).opacity(0.68), location: 0),
                            .init(color: accentColor.mix(with: .black, by: 0.82).opacity(0.42), location: 0.48),
                            .init(color: .clear, location: 1.0)
                        ],
                        startPoint: .topTrailing,
                        endPoint: .bottomLeading
                    )

                    // Broad, soft moonlight bloom following the moon.
                    RadialGradient(
                        colors: [
                            accentColor.mix(with: .white, by: 0.30).opacity(0.14 * haloBreath * moonFade),
                            accentColor.mix(with: .black, by: 0.45).opacity(0.08 * haloBreath * moonFade),
                            .clear
                        ],
                        center: .center,
                        startRadius: 8,
                        endRadius: 270
                    )
                    .frame(width: 540, height: 540)
                    .position(x: w * moonX, y: h * moonY)
                    .blur(radius: 32)

                    // Stylized pixel-art crescent moon drifting right -> left.
                    PixelCrescentMoonShape()
                        .fill(
                            LinearGradient(
                                colors: [
                                    Color.white.opacity(0.28 * moonFade),
                                    accentColor.mix(with: .white, by: 0.58).opacity(0.16 * moonFade)
                                ],
                                startPoint: .topLeading,
                                endPoint: .bottomTrailing
                            )
                        )
                        .frame(width: 44, height: 44)
                        .position(x: w * moonX, y: h * moonY)
                        .shadow(color: accentColor.mix(with: .white, by: 0.5).opacity(0.18 * moonFade), radius: 12)

                    // Two parallax speeds of pixel-art stars with organic, irregular twinkles looping right -> left.
                    ForEach(0..<Self.stars.count, id: \.self) { i in
                        let s = Self.stars[i]
                        let raw = (s.baseX - t * s.speed).truncatingRemainder(dividingBy: 1.0)
                        let norm = raw < 0 ? raw + 1.0 : raw
                        let sx = 0.16 + norm * 0.90
                        let edgeFade = Self.horizontalFade(sx)
                        // Incommensurate harmonics + rare sharp glint so twinkles feel random rather than mechanical.
                        let waveA = 0.5 + 0.5 * sin(t * s.twinkleSpeed + s.phase)
                        let waveB = 0.5 + 0.5 * sin(t * (s.twinkleSpeed * 1.61803) + s.phase * 2.3)
                        let glint = pow(max(0.0, sin(t * (s.twinkleSpeed * 0.47) + s.phase * 3.7)), 8.0)
                        let twinkle = min(1.0, 0.18 + 0.42 * waveA * waveB + 0.55 * glint)
                        let bobY = 1.5 * CGFloat(sin(t * 0.30 + s.phase))
                        let isLarge = s.size >= 4.0

                        PixelStarShape(detailed: isLarge, sparkle: glint > 0.35)
                            .fill(Color.white.opacity(0.34 * twinkle * edgeFade))
                            .frame(width: s.size * 2.2, height: s.size * 2.2)
                            .position(x: w * sx, y: h * s.y + bobY)
                    }
                }
            }
            // Wide, feather-soft sky mask across the upper region so there is never a hard edge.
            .mask(
                LinearGradient(
                    stops: [
                        .init(color: .white, location: 0),
                        .init(color: .white.opacity(0.75), location: 0.42),
                        .init(color: .clear, location: 0.82)
                    ],
                    startPoint: .top,
                    endPoint: .bottom
                )
            )
        }
    }
}

/// Crisp 12x12 pixel-art crescent moon.
private struct PixelCrescentMoonShape: Shape {
    private static let rows: [String] = [
        "....XXXX....",
        "..XXXX......",
        ".XXXX.......",
        ".XXX........",
        "XXXX........",
        "XXXX........",
        "XXXX........",
        "XXXX........",
        ".XXX........",
        ".XXXX......X",
        "..XXXXX..XX.",
        "....XXXXX..."
    ]

    func path(in rect: CGRect) -> Path {
        let grid = Self.rows.count
        let px = min(rect.width, rect.height) / CGFloat(grid)
        let ox = rect.midX - px * CGFloat(grid) / 2
        let oy = rect.midY - px * CGFloat(grid) / 2
        var path = Path()
        for (r, row) in Self.rows.enumerated() {
            for (c, ch) in row.enumerated() where ch == "X" {
                path.addRect(CGRect(x: ox + CGFloat(c) * px, y: oy + CGFloat(r) * px, width: px + 0.15, height: px + 0.15))
            }
        }
        return path
    }
}

/// Crisp pixel-art star: 3x3 cross/dot for distant stars, 5x5 sparkle cross for brighter stars.
private struct PixelStarShape: Shape {
    let detailed: Bool
    let sparkle: Bool

    private static let smallDot: [String] = [
        "...",
        ".X.",
        "..."
    ]

    private static let smallCross: [String] = [
        ".X.",
        "XXX",
        ".X."
    ]

    private static let largeRest: [String] = [
        ".....",
        "..X..",
        ".XXX.",
        "..X..",
        "....."
    ]

    private static let largeSparkle: [String] = [
        "..X..",
        "..X..",
        "XXXXX",
        "..X..",
        "..X.."
    ]

    func path(in rect: CGRect) -> Path {
        let rows: [String] = detailed
            ? (sparkle ? Self.largeSparkle : Self.largeRest)
            : (sparkle ? Self.smallCross : Self.smallDot)
        let grid = rows.count
        let px = min(rect.width, rect.height) / CGFloat(grid)
        let ox = rect.midX - px * CGFloat(grid) / 2
        let oy = rect.midY - px * CGFloat(grid) / 2
        var path = Path()
        for (r, row) in rows.enumerated() {
            for (c, ch) in row.enumerated() where ch == "X" {
                path.addRect(CGRect(x: ox + CGFloat(c) * px, y: oy + CGFloat(r) * px, width: px + 0.15, height: px + 0.15))
            }
        }
        return path
    }
}
