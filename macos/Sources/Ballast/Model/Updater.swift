import AppKit
import CryptoKit
import Foundation
import Observation
import Security

nonisolated struct UpdateRelease: Sendable, Equatable {
    var version: [Int]
    var label: String
    var notes: String
    var url: URL
    var sha256: String
}

nonisolated enum UpdateFeed {
    static let defaultURL = URL(string: "https://cdn.tekcify.com/ballast/latest.json")!

    static func parseVersion(_ text: String?) -> [Int]? {
        guard var text = text?.trimmingCharacters(in: .whitespaces), !text.isEmpty else { return nil }
        if text.first == "v" || text.first == "V" { text.removeFirst() }
        let prefix = text.prefix { $0.isASCII && ($0.isNumber || $0 == ".") }
        let parts = prefix.split(separator: ".")
        guard !parts.isEmpty, parts.count <= 4 else { return nil }
        var numbers: [Int] = []
        for part in parts {
            guard let value = Int(part) else { return nil }
            numbers.append(value)
        }
        return numbers + Array(repeating: 0, count: 4 - numbers.count)
    }

    static func isNewer(_ candidate: [Int], than current: [Int]) -> Bool {
        for (a, b) in zip(candidate, current) where a != b { return a > b }
        return false
    }

    static func label(_ version: [Int]) -> String {
        var parts = version
        while parts.count > 2, parts.last == 0 { parts.removeLast() }
        return parts.map(String.init).joined(separator: ".")
    }

    static func isAllowed(_ url: URL) -> Bool {
        if url.scheme == "https" { return true }
        return url.scheme == "http" && ["127.0.0.1", "localhost", "::1"].contains(url.host ?? "")
    }

    static func parse(_ data: Data, key: String = "mac") -> UpdateRelease? {
        guard let root = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let version = parseVersion(root["version"] as? String),
              let asset = root[key] as? [String: Any],
              let link = asset["url"] as? String,
              let url = URL(string: link), isAllowed(url),
              let sha = asset["sha256"] as? String, isSHA256(sha)
        else { return nil }
        let notes = (root["notes"] as? String ?? "").trimmingCharacters(in: .whitespacesAndNewlines)
        return UpdateRelease(version: version, label: label(version), notes: notes, url: url, sha256: sha.lowercased())
    }

    static func isSHA256(_ text: String) -> Bool {
        text.count == 64 && text.allSatisfy(\.isHexDigit)
    }

    static func sha256(of file: URL) throws -> String {
        let handle = try FileHandle(forReadingFrom: file)
        defer { try? handle.close() }
        var hasher = SHA256()
        while let chunk = try handle.read(upToCount: 1 << 20), !chunk.isEmpty {
            hasher.update(data: chunk)
        }
        return hasher.finalize().map { String(format: "%02x", $0) }.joined()
    }
}

nonisolated enum UpdateError: LocalizedError {
    case server
    case checksum
    case notSigned
    case signature
    case version
    case mount
    case copy

    var errorDescription: String? {
        switch self {
        case .server: "Ballast couldn't reach the update server."
        case .checksum: "The download didn't match its checksum."
        case .notSigned: "This copy of Ballast isn't signed, so it can't check the update."
        case .signature: "The update isn't signed by Tekcify, so Ballast left it alone."
        case .version: "The download wasn't the version it said it was."
        case .mount: "Ballast couldn't open the downloaded disk image."
        case .copy: "Ballast couldn't copy the new version into place."
        }
    }
}

@Observable
final class Updater {
    enum State: Equatable {
        case idle
        case checking
        case upToDate
        case available
        case downloading(Double)
        case installing
        case failed(String)
    }

    private(set) var state: State = .idle
    private(set) var release: UpdateRelease?
    var onAnnounce: ((UpdateRelease) -> Void)?
    var onToast: ((String, Bool) -> Void)?

    private let prefs: Preferences
    private var loop: Task<Void, Never>?
    private var wakeObserver: NSObjectProtocol?

    init(prefs: Preferences) {
        self.prefs = prefs
    }

    nonisolated static var currentVersion: [Int] {
        UpdateFeed.parseVersion(Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String) ?? [0, 0, 0, 0]
    }

    nonisolated static var currentLabel: String { UpdateFeed.label(currentVersion) }

    nonisolated static var feedURL: URL {
        if let custom = ProcessInfo.processInfo.environment["BALLAST_UPDATE_FEED"], let url = URL(string: custom) {
            return url
        }
        return UpdateFeed.defaultURL
    }

    static var bundleURL: URL? {
        let url = Bundle.main.bundleURL
        return url.pathExtension == "app" ? url : nil
    }

    var isWorking: Bool {
        switch state {
        case .checking, .downloading, .installing: true
        default: false
        }
    }

    var buttonTitle: String {
        switch state {
        case .downloading(let p): "Updating \(Int((p * 100).rounded()))%"
        case .installing: "Installing…"
        default: "Update to \(release?.label ?? "")"
        }
    }

    var statusText: String {
        switch state {
        case .idle: "Ballast \(Self.currentLabel)"
        case .checking: "Checking for updates…"
        case .upToDate: "Ballast \(Self.currentLabel) is the latest."
        case .available:
            release.map { $0.notes.isEmpty ? "Ballast \($0.label) is out." : "Ballast \($0.label) is out. \($0.notes)" } ?? ""
        case .downloading(let p): "Downloading \(release?.label ?? "")… \(Int((p * 100).rounded()))%"
        case .installing: "Installing \(release?.label ?? "")…"
        case .failed(let message): "Couldn't update. \(message)"
        }
    }

    func start() {
        guard loop == nil, Self.bundleURL != nil else { return }
        finishPreviousUpdate()
        loop = Task { [weak self] in
            try? await Task.sleep(for: .seconds(20))
            while !Task.isCancelled {
                if self?.prefs.checkForUpdates == true { await self?.check(manual: false) }
                try? await Task.sleep(for: .seconds(3600))
            }
        }
        wakeObserver = NSWorkspace.shared.notificationCenter.addObserver(
            forName: NSWorkspace.didWakeNotification, object: nil, queue: .main
        ) { [weak self] _ in
            Task { @MainActor in
                guard let self, self.prefs.checkForUpdates else { return }
                try? await Task.sleep(for: .seconds(10))
                await self.check(manual: false)
            }
        }
    }

    func preview(_ release: UpdateRelease) {
        self.release = release
        state = .available
    }

    func setAutomatic(_ on: Bool) {
        prefs.checkForUpdates = on
        if on, release == nil { Task { await check(manual: false) } }
    }

    func check(manual: Bool) async {
        guard !isWorking else { return }
        if manual { state = .checking }
        do {
            let found = try await Self.fetch()
            release = found.flatMap { UpdateFeed.isNewer($0.version, than: Self.currentVersion) ? $0 : nil }
            if let release {
                state = .available
                announceOnce(release)
            } else {
                state = manual ? .upToDate : .idle
            }
        } catch {
            if manual {
                fail(UpdateError.server.localizedDescription)
            } else {
                state = release == nil ? .idle : .available
            }
        }
    }

    func install(relaunch: Bool = true) async {
        guard let release, !isWorking, let current = Self.bundleURL else { return }
        state = .downloading(0)
        do {
            let report: @Sendable (Double) -> Void = { [weak self] progress in
                Task { @MainActor in
                    if case .downloading = self?.state { self?.state = .downloading(progress) }
                }
            }
            let dmg = try await Task.detached { try await Self.download(release, progress: report) }.value

            guard Self.canReplace(current) else {
                NSWorkspace.shared.open(dmg)
                state = .available
                onToast?("Drag Ballast \(release.label) into Applications to finish updating.", false)
                return
            }

            state = .installing
            try await Task.detached { try Self.replace(current, from: dmg, release: release) }.value
            try? FileManager.default.removeItem(at: dmg.deletingLastPathComponent())
            UserDefaults.standard.set(release.label, forKey: "updatedTo")
            if relaunch {
                Self.relaunch(current)
                NSApp.terminate(nil)
            }
        } catch {
            fail(error.localizedDescription)
        }
    }

    private func fail(_ message: String) {
        state = .failed(message)
        onToast?("Couldn't update. \(message)", true)
    }

    private func announceOnce(_ release: UpdateRelease) {
        guard UserDefaults.standard.string(forKey: "announcedUpdate") != release.label else { return }
        UserDefaults.standard.set(release.label, forKey: "announcedUpdate")
        onAnnounce?(release)
    }

    private func finishPreviousUpdate() {
        if let updated = UserDefaults.standard.string(forKey: "updatedTo") {
            UserDefaults.standard.removeObject(forKey: "updatedTo")
            if updated == Self.currentLabel { onToast?("Updated to Ballast \(updated).", false) }
        }
        guard let parent = Self.bundleURL?.deletingLastPathComponent(),
              let leftovers = try? FileManager.default.contentsOfDirectory(atPath: parent.path)
        else { return }
        for name in leftovers where name.hasPrefix(".Ballast-update-") {
            try? FileManager.default.removeItem(at: parent.appendingPathComponent(name))
        }
    }

    nonisolated private static func fetch() async throws -> UpdateRelease? {
        var request = URLRequest(url: feedURL, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: 30)
        request.setValue("Ballast/\(currentLabel) (macOS)", forHTTPHeaderField: "User-Agent")
        let (data, response) = try await URLSession.shared.data(for: request)
        guard (response as? HTTPURLResponse)?.statusCode == 200 else { throw UpdateError.server }
        return UpdateFeed.parse(data)
    }

    nonisolated private static func download(
        _ release: UpdateRelease,
        progress: @escaping @Sendable (Double) -> Void
    ) async throws -> URL {
        let folder = FileManager.default.temporaryDirectory
            .appendingPathComponent("ballast-update-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        let file = folder.appendingPathComponent("Ballast-\(release.label).dmg")

        let (bytes, response) = try await URLSession.shared.bytes(from: release.url)
        guard (response as? HTTPURLResponse)?.statusCode == 200 else { throw UpdateError.server }
        let total = response.expectedContentLength

        FileManager.default.createFile(atPath: file.path, contents: nil)
        let handle = try FileHandle(forWritingTo: file)
        var buffer = Data()
        buffer.reserveCapacity(1 << 16)
        var received: Int64 = 0
        var reported = -1
        do {
            for try await byte in bytes {
                buffer.append(byte)
                guard buffer.count >= 1 << 16 else { continue }
                try handle.write(contentsOf: buffer)
                received += Int64(buffer.count)
                buffer.removeAll(keepingCapacity: true)
                if total > 0 {
                    let percent = Int(received * 100 / total)
                    if percent != reported {
                        reported = percent
                        progress(Double(received) / Double(total))
                    }
                }
            }
            try handle.write(contentsOf: buffer)
            try handle.close()
        } catch {
            try? handle.close()
            throw error
        }

        guard try UpdateFeed.sha256(of: file) == release.sha256 else {
            try? FileManager.default.removeItem(at: folder)
            throw UpdateError.checksum
        }
        progress(1)
        return file
    }

    nonisolated static func canReplace(_ current: URL) -> Bool {
        let path = current.path
        guard !path.hasPrefix("/Volumes/"), !path.contains("/AppTranslocation/") else { return false }
        return FileManager.default.isWritableFile(atPath: current.deletingLastPathComponent().path)
    }

    nonisolated static func replace(_ current: URL, from dmg: URL, release: UpdateRelease) throws {
        let mount = dmg.deletingLastPathComponent().appendingPathComponent("mount", isDirectory: true)
        try FileManager.default.createDirectory(at: mount, withIntermediateDirectories: true)
        guard Shell.status("/usr/bin/hdiutil", [
            "attach", "-nobrowse", "-readonly", "-noautoopen", "-mountpoint", mount.path, dmg.path,
        ]) == 0 else { throw UpdateError.mount }
        defer { _ = Shell.status("/usr/bin/hdiutil", ["detach", mount.path, "-force"]) }

        let candidate = mount.appendingPathComponent("Ballast.app")
        guard FileManager.default.fileExists(atPath: candidate.path) else { throw UpdateError.mount }
        try verifySignature(candidate, matching: current)

        let info = NSDictionary(contentsOf: candidate.appendingPathComponent("Contents/Info.plist"))
        guard UpdateFeed.parseVersion(info?["CFBundleShortVersionString"] as? String) == release.version else {
            throw UpdateError.version
        }

        let staged = current.deletingLastPathComponent()
            .appendingPathComponent(".Ballast-update-\(UUID().uuidString).app", isDirectory: true)
        guard Shell.status("/usr/bin/ditto", [candidate.path, staged.path]) == 0 else {
            try? FileManager.default.removeItem(at: staged)
            throw UpdateError.copy
        }
        do {
            _ = try FileManager.default.replaceItemAt(current, withItemAt: staged)
        } catch {
            try? FileManager.default.removeItem(at: staged)
            throw UpdateError.copy
        }
    }

    nonisolated static func teamIdentifier(of bundle: URL) -> String? {
        var code: SecStaticCode?
        guard SecStaticCodeCreateWithPath(bundle as CFURL, [], &code) == errSecSuccess, let code else { return nil }
        var info: CFDictionary?
        guard SecCodeCopySigningInformation(code, SecCSFlags(rawValue: kSecCSSigningInformation), &info) == errSecSuccess,
              let dictionary = info as? [String: Any]
        else { return nil }
        return dictionary[kSecCodeInfoTeamIdentifier as String] as? String
    }

    nonisolated static func verifySignature(_ candidate: URL, matching current: URL) throws {
        guard let team = teamIdentifier(of: current) else { throw UpdateError.notSigned }
        let identifier = Bundle(url: current)?.bundleIdentifier ?? "com.tekcify.ballast"
        let text = "anchor apple generic and identifier \"\(identifier)\" and certificate leaf[subject.OU] = \"\(team)\""
        var requirement: SecRequirement?
        var code: SecStaticCode?
        guard SecRequirementCreateWithString(text as CFString, [], &requirement) == errSecSuccess, let requirement,
              SecStaticCodeCreateWithPath(candidate as CFURL, [], &code) == errSecSuccess, let code
        else { throw UpdateError.signature }
        let flags = SecCSFlags(rawValue: kSecCSCheckAllArchitectures | kSecCSStrictValidate | kSecCSCheckNestedCode)
        guard SecStaticCodeCheckValidity(code, flags, requirement) == errSecSuccess else { throw UpdateError.signature }
    }

    static func relaunch(_ app: URL) {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/bin/sh")
        process.arguments = [
            "-c",
            "while /bin/kill -0 \"$1\" 2>/dev/null; do /bin/sleep 0.2; done; /usr/bin/open \"$2\"",
            "sh", String(ProcessInfo.processInfo.processIdentifier), app.path,
        ]
        try? process.run()
    }
}
