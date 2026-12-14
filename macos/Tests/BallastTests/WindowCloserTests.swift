import Testing
@testable import Ballast

struct WindowCloserTests {
    @Test func aTitleNamesTheProjectOnlyAsAWholePart() {
        #expect(WindowCloser.titleNames("app.ts — shop — Visual Studio Code", project: "shop"))
        #expect(WindowCloser.titleNames("shop — Cursor", project: "shop"))
        #expect(WindowCloser.titleNames("README.md - shop - Visual Studio Code", project: "shop"))
        #expect(WindowCloser.titleNames("● main.py — data tools — Visual Studio Code", project: "data tools"))
        #expect(!WindowCloser.titleNames("app.ts — shopfront — Visual Studio Code", project: "shop"))
        #expect(!WindowCloser.titleNames("shop.md — notes — Visual Studio Code", project: "shop"))
        #expect(!WindowCloser.titleNames("Visual Studio Code", project: ""))
    }
}
