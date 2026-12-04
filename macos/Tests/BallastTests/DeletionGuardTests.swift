import Foundation
import Testing
@testable import Ballast

struct DeletionGuardTests {
    private let home = "/Users/ballast-guard-test"

    private var guardrail: DeletionGuard {
        DeletionGuard(home: home, targets: CleanupTarget.all(home: home, includeDependencies: true))
    }

    @Test func theTrashCanBeEmptied() {
        #expect(guardrail.rejection(for: home + "/.Trash") == nil)
    }

    @Test func knownTargetsAreAllowed() {
        #expect(guardrail.rejection(for: home + "/Library/Caches/com.example.app") == nil)
        #expect(guardrail.rejection(for: home + "/Library/Developer/Xcode/DerivedData/App-abc") == nil)
        #expect(guardrail.rejection(for: home + "/code/web/.next") == nil)
    }

    @Test func everythingElseIsRefused() {
        #expect(guardrail.rejection(for: home) == "the home folder itself")
        #expect(guardrail.rejection(for: home + "/Library") == "too close to the top of the home folder")
        #expect(guardrail.rejection(for: "/Library/Caches/x") == "outside the home folder")
        #expect(guardrail.rejection(for: home + "/code/.git/.turbo") == "inside .git, which Ballast never deletes from")
        #expect(guardrail.rejection(for: home + "/Desktop/web/.next/cache") == "inside Desktop, which Ballast never deletes from")
        #expect(guardrail.rejection(for: home + "/Downloads/big") == "not a path Ballast knows how to clean")
    }

    /// A target that names one folder or file allows exactly that path, not
    /// whatever happens to sit inside or beside it.
    @Test func singlePathTargetsAllowOnlyThemselves() {
        #expect(guardrail.rejection(for: home + "/.npm/_cacache") == nil)
        #expect(guardrail.rejection(for: home + "/Library/Caches/com.apple.dt.Xcode") == nil)
        let dockerDisk = home + "/Library/Containers/com.docker.docker/Data/vms/0/data/Docker.raw"
        #expect(guardrail.rejection(for: dockerDisk) == nil)

        #expect(guardrail.rejection(for: home + "/.Trash/report.pdf") == "not a path Ballast knows how to clean")
        #expect(guardrail.rejection(for: home + "/.npm/_cacache/index-v5") == "not a path Ballast knows how to clean")
        #expect(guardrail.rejection(for: home + "/Library/Caches/com.apple.dt.Xcode/SomeIndex") != nil)
        #expect(guardrail.rejection(for: home + "/Library/Containers/com.docker.docker/Data/vms/0/data/other.img")
            == "inside Library, which Ballast never deletes from")
    }

    @Test func cachesTheGuardWouldRefuseAreShownButNeverOffered() {
        let refused = guardrail.offer(.safe, reason: "r", for: home + "/Documents/web/.next/cache")
        #expect(refused.risk == .reportOnly)
        #expect(refused.reason == "Inside Documents.")

        let allowed = guardrail.offer(.safe, reason: "r", for: home + "/code/web/.next")
        #expect(allowed.risk == .safe)
        #expect(allowed.reason == "r")

        let kept = guardrail.offer(.reportOnly, reason: "yours", for: home + "/Downloads")
        #expect(kept.risk == .reportOnly)
        #expect(kept.reason == "yours")
    }
}
