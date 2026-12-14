import Foundation

/// Settings storage for one test. The suite is named by a path in the temporary
/// folder, so its file lands there and never in ~/Library/Preferences, where a
/// suite named like "ballast.tests.x" would leave one file behind per run.
enum ScratchDefaults {
    static func make(_ tag: String) -> UserDefaults {
        UserDefaults(suiteName: NSTemporaryDirectory() + "ballast-tests-\(tag)-\(UUID().uuidString)")!
    }
}
