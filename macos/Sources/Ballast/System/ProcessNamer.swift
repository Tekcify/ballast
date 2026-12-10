import Foundation

/// The shared naming sheet, `shared/naming/process-names.json`. The app carries
/// a generated copy (`ProcessNamesSheet`), and a test keeps the two identical.
nonisolated struct NamingSpec: Decodable, Sendable {
    nonisolated struct Rule: Decodable, Sendable {
        var name: String
        var executables: [String]
        var contains: [String]
        var names: [String]
        /// agent, mcp, languageServer, devServer, daemon or notebook.
        var kind: String?
        /// Extensions (".py") or file names a language server needs in its folder.
        var workspaceFiles: [String]
        /// Advice shown when the tool keeps growing.
        var tip: String?

        private enum CodingKeys: String, CodingKey { case name, executables, contains, names, kind, workspaceFiles, tip }

        init(from decoder: any Decoder) throws {
            let container = try decoder.container(keyedBy: CodingKeys.self)
            name = try container.decode(String.self, forKey: .name)
            executables = try container.decodeIfPresent([String].self, forKey: .executables) ?? []
            contains = try container.decodeIfPresent([String].self, forKey: .contains) ?? []
            names = try container.decodeIfPresent([String].self, forKey: .names) ?? []
            kind = try container.decodeIfPresent(String.self, forKey: .kind)
            workspaceFiles = try container.decodeIfPresent([String].self, forKey: .workspaceFiles) ?? []
            tip = try container.decodeIfPresent(String.self, forKey: .tip)
        }
    }

    /// An editor or terminal that agents run inside, found by its install path.
    nonisolated struct Host: Decodable, Sendable {
        var name: String
        var paths: [String]
        /// The editor's folder under Application Support, where
        /// User/globalStorage/storage.json lists its open windows. Nil for terminals.
        var settingsFolders: [String]?

        func matches(_ executablePath: String?) -> Bool {
            guard let executablePath else { return false }
            return paths.contains { executablePath.range(of: $0, options: .caseInsensitive) != nil }
        }
    }

    /// How the sheet sorts names into kinds of tool.
    nonisolated struct Kinds: Decodable, Sendable {
        var mcpWords: [String]
        var mcpContains: [String]
        var orphanKinds: [String]
        var duplicateKinds: [String]
        var hosts: [Host]

        static let none = Kinds(mcpWords: [], mcpContains: [], orphanKinds: [], duplicateKinds: [], hosts: [])
    }

    nonisolated struct SheetError: Error, Sendable {
        var message: String
    }

    var runtimes: [String]
    /// Editors that run extension scripts with their own executable. They count
    /// as a runtime only for a script inside one of `editorScriptFolders`.
    private var editorRuntimeList: [String]?
    private var editorScriptFolderList: [String]?
    var editorRuntimes: [String] { editorRuntimeList ?? [] }
    var editorScriptFolders: [String] { editorScriptFolderList ?? [] }
    var launchers: [String]
    var packageRunners: [String]
    var packageCommands: [String]
    var scriptCommands: [String]
    var subcommandRuntimes: [String]
    var subcommandSkips: [String]
    var aliases: [String: String]
    var moduleFlags: [String]
    var jarFlags: [String]
    var valueFlags: [String]
    var scriptExtensions: [String]
    var genericFiles: [String]
    var genericFolders: [String]
    /// Install folders of desktop apps, which keep their own names. Optional so an
    /// older or test sheet without it still loads.
    private var appPathList: [String]?
    var appPaths: [String] { appPathList ?? [] }
    var rules: [Rule]
    private var kindList: Kinds?
    var kinds: Kinds { kindList ?? .none }

    private enum CodingKeys: String, CodingKey {
        case runtimes, launchers, packageRunners, packageCommands, scriptCommands, subcommandRuntimes, subcommandSkips
        case aliases, moduleFlags, jarFlags, valueFlags, scriptExtensions, genericFiles, genericFolders, rules
        case appPathList = "appPaths"
        case editorRuntimeList = "editorRuntimes"
        case editorScriptFolderList = "editorScriptFolders"
        case kindList = "kinds"
    }

    /// The bundled sheet. Nil only if the copy is broken, which a test catches;
    /// processes then keep their executable's name.
    static let standard: NamingSpec? = try? parse(Data(ProcessNamesSheet.json.utf8))

    static func parse(_ data: Data) throws -> NamingSpec {
        let spec = try JSONDecoder().decode(NamingSpec.self, from: data)
        for rule in spec.rules {
            if rule.name.trimmingCharacters(in: .whitespaces).isEmpty {
                throw SheetError(message: "a naming rule has no name")
            }
            if rule.executables.isEmpty && rule.contains.isEmpty && rule.names.isEmpty {
                throw SheetError(message: "\(rule.name): the rule matches nothing")
            }
        }
        return spec
    }
}

/// Names a process by what it runs: `node` running
/// `npm exec chrome-devtools-mcp@latest` becomes `chrome-devtools-mcp`.
/// Returns nil when there is nothing better than the executable's own name.
/// The command line is read here and never kept: only the name leaves.
/// This mirrors `ProcessNamer` in `windows/src/Ballast.Core`; both are checked
/// against `shared/naming/samples.json`.
nonisolated enum ProcessNamer {
    /// True when the command line could change the name, so the probe only
    /// reads command lines for runtimes and launchers.
    static func wantsArguments(_ executable: String?, spec: NamingSpec? = NamingSpec.standard) -> Bool {
        guard let spec, let executable else { return false }
        let leaf = lookup(leafOf(executable), spec)
        return spec.runtimes.contains(leaf) || spec.launchers.contains(leaf) || spec.editorRuntimes.contains(leaf)
    }

    static func name(executable: String?, arguments: [String], spec: NamingSpec? = NamingSpec.standard) -> String? {
        guard let spec else { return nil }
        if let executable, spec.appPaths.contains(where: { executable.range(of: $0, options: .caseInsensitive) != nil }) {
            return nil
        }
        var tokens = tokenize(arguments)
        let exeLeaf = lookup(leafOf(executable ?? tokens.first ?? ""), spec)

        for rule in spec.rules where rule.executables.contains(exeLeaf) {
            return rule.name
        }
        if spec.editorRuntimes.contains(exeLeaf) {
            // Only an extension's script makes the editor a runtime; a file or
            // folder it was asked to open does not.
            guard let script = tokens.dropFirst().first(where: { !$0.hasPrefix("-") })?.replacingOccurrences(of: "\\", with: "/"),
                  script.lowercased().hasSuffix(".js"),
                  spec.editorScriptFolders.contains(where: { script.range(of: $0, options: .caseInsensitive) != nil })
            else { return nil }
            tokens = ["node"] + tokens.dropFirst()
        } else if !(spec.runtimes.contains(exeLeaf) || spec.launchers.contains(exeLeaf)) {
            return nil
        }
        guard !tokens.isEmpty,
              let derived = derive(tokens, spec)
        else { return nil }

        let evidence = derived.evidence.replacingOccurrences(of: "\\", with: "/")
        for rule in spec.rules {
            if rule.contains.contains(where: { evidence.range(of: $0, options: .caseInsensitive) != nil }) {
                return rule.name
            }
            if (rule.names + rule.executables).contains(where: { $0.caseInsensitiveCompare(derived.name) == .orderedSame }) {
                return rule.name
            }
        }
        return isPlausible(derived.name) ? derived.name : nil
    }

    /// A name made from a command line must look like a name, not a token or
    /// a key someone passed as an argument.
    static func isPlausible(_ name: String) -> Bool {
        let length = name.utf16.count
        guard length > 0, length <= 60, !name.contains("=") else { return false }
        if name.unicodeScalars.contains(where: { $0.properties.generalCategory == .control }) { return false }
        let digits = name.unicodeScalars.filter { $0.value >= 48 && $0.value <= 57 }.count
        return !(length >= 20 && digits >= 6 && !hasSeparator(name))
    }

    // MARK: Derivation

    private nonisolated struct Derived {
        var name: String
        var evidence: String
    }

    /// A program that set its own title (`npm exec …`, `next-server (v16)`)
    /// leaves the whole title in the first argument, so it is split on spaces.
    private static func tokenize(_ arguments: [String]) -> [String] {
        var tokens = arguments.filter { !$0.isEmpty }
        if let first = tokens.first, first.contains(" "), !isRooted(first) {
            tokens.replaceSubrange(0...0, with: first.split(separator: " ").map(String.init))
        }
        return tokens
    }

    private static func derive(_ tokens: [String], _ spec: NamingSpec) -> Derived? {
        let first = lookup(leafOf(tokens[0]), spec)
        if spec.launchers.contains(first) { return fromLauncher(first, tokens, 1, spec) }
        if spec.runtimes.contains(first) { return fromRuntime(first, tokens, 1, spec) }
        // The program replaced its title: that title is its name.
        let title = leafOf(tokens[0])
        return title.isEmpty ? nil : Derived(name: title, evidence: tokens.joined(separator: " "))
    }

    private static func fromRuntime(_ runtime: String, _ tokens: [String], _ start: Int, _ spec: NamingSpec) -> Derived? {
        var i = start
        while i < tokens.count {
            let token = tokens[i]
            if token == "--" {
                i += 1
                continue
            }
            if spec.moduleFlags.contains(token) {
                return i + 1 < tokens.count ? Derived(name: tokens[i + 1], evidence: tokens[i + 1]) : nil
            }
            if spec.jarFlags.contains(token) {
                return i + 1 < tokens.count ? Derived(name: fromPath(tokens[i + 1], spec), evidence: tokens[i + 1]) : nil
            }
            if token.hasPrefix("-") {
                i += spec.valueFlags.contains(token) ? 2 : 1
                continue
            }
            if spec.subcommandRuntimes.contains(runtime), !looksLikeFile(token, spec) {
                if spec.subcommandSkips.contains(token) {
                    i += 1
                    continue
                }
                return Derived(name: "\(runtime) \(token)", evidence: token)
            }
            if runtime.hasPrefix("java"), !hasSeparator(token) {
                // A main class such as org.gradle.launcher.daemon.bootstrap.GradleDaemon.
                let main = token.lastIndex(of: ".").map { String(token[token.index(after: $0)...]) } ?? token
                return Derived(name: main, evidence: token)
            }
            return fromScript(token, tokens, i, spec)
        }
        return nil
    }

    private static func fromScript(_ script: String, _ tokens: [String], _ i: Int, _ spec: NamingSpec) -> Derived? {
        let leaf = lookup(leafOf(script), spec)
        let package = packageOf(script, spec)
        if spec.launchers.contains(leaf) { return fromLauncher(leaf, tokens, i + 1, spec) }
        if let package, spec.launchers.contains(package) { return fromLauncher(package, tokens, i + 1, spec) }
        return Derived(name: package ?? fromPath(script, spec), evidence: script)
    }

    private static func fromLauncher(_ launcher: String, _ tokens: [String], _ start: Int, _ spec: NamingSpec) -> Derived? {
        var packageNext = spec.packageRunners.contains(launcher)
        var i = start
        while i < tokens.count {
            let token = tokens[i]
            if token == "--" {
                i += 1
                continue
            }
            if token.hasPrefix("--package=") {
                let package = withoutVersion(String(token.dropFirst("--package=".count)))
                return Derived(name: package, evidence: package)
            }
            if token.hasPrefix("-") {
                i += spec.valueFlags.contains(token) ? 2 : 1
                continue
            }
            if packageNext { return Derived(name: withoutVersion(token), evidence: token) }
            if spec.packageCommands.contains(token) {
                packageNext = true
                i += 1
                continue
            }
            if spec.scriptCommands.contains(token) {
                var j = i + 1
                while j < tokens.count, tokens[j].hasPrefix("-") { j += 1 }
                guard j < tokens.count else { return nil }
                return looksLikeFile(tokens[j], spec)
                    ? fromScript(tokens[j], tokens, j, spec)
                    : Derived(name: "\(launcher) \(token) \(tokens[j])", evidence: tokens[j])
            }
            if looksLikeFile(token, spec) { return fromScript(token, tokens, i, spec) }
            return Derived(name: "\(launcher) \(token)", evidence: token)
        }
        return nil
    }

    // MARK: Paths

    /// The path's folders and file, with "." dropped and ".." taken back, so
    /// node_modules/.bin/../vitest/vitest.mjs reads as node_modules/vitest/vitest.mjs.
    /// A ".." with nothing before it names nothing and is dropped too.
    private static func components(of path: String) -> [String] {
        var parts: [String] = []
        for part in path.split(whereSeparator: { $0 == "/" || $0 == "\\" }).map(String.init) {
            if part == "." { continue }
            if part == ".." { _ = parts.popLast(); continue }
            parts.append(part)
        }
        return parts
    }

    /// The package a script belongs to, from its last node_modules folder.
    private static func packageOf(_ path: String, _ spec: NamingSpec) -> String? {
        let parts = components(of: path)
        guard let index = parts.lastIndex(of: "node_modules"), index + 1 < parts.count else { return nil }
        let next = parts[index + 1]
        if next == ".bin" { return index + 2 < parts.count ? withoutExtension(parts[index + 2], spec) : nil }
        if next.hasPrefix("@") { return index + 2 < parts.count ? "\(next)/\(parts[index + 2])" : nil }
        return next
    }

    /// The script's own name, or for a generic one such as dist/server.js the
    /// nearest folder that says what it is.
    private static func fromPath(_ path: String, _ spec: NamingSpec) -> String {
        let parts = components(of: path)
        guard let last = parts.last else { return path }
        let leaf = withoutExtension(last, spec)
        guard spec.genericFiles.contains(leaf.lowercased()) else { return leaf }
        for folder in parts.dropLast().reversed()
        where !spec.genericFolders.contains(folder.lowercased()) && !folder.hasSuffix(":") {
            return folder
        }
        return leaf
    }

    private static func withoutExtension(_ file: String, _ spec: NamingSpec) -> String {
        guard let dot = file.lastIndex(of: "."), dot > file.startIndex else { return file }
        let ext = file[file.index(after: dot)...].lowercased()
        return spec.scriptExtensions.contains(ext) ? String(file[..<dot]) : file
    }

    /// chrome-devtools-mcp@latest → chrome-devtools-mcp; @scope/pkg@1 → @scope/pkg.
    private static func withoutVersion(_ package: String) -> String {
        guard let at = package.lastIndex(of: "@"), at > package.startIndex else { return package }
        return String(package[..<at])
    }

    private static func hasSeparator(_ token: String) -> Bool {
        token.contains("/") || token.contains("\\")
    }

    private static func looksLikeFile(_ token: String, _ spec: NamingSpec) -> Bool {
        hasSeparator(token) || withoutExtension(token, spec) != token
    }

    private static func isRooted(_ token: String) -> Bool {
        if token.hasPrefix("/") || token.hasPrefix("~") || token.hasPrefix(".") { return true }
        let chars = Array(token)
        return chars.count > 2 && chars[0].isASCII && chars[0].isLetter && chars[1] == ":"
            && (chars[2] == "\\" || chars[2] == "/")
    }

    private static func leafOf(_ path: String) -> String {
        var trimmed = Substring(path)
        while let last = trimmed.last, last == "/" || last == "\\" { trimmed = trimmed.dropLast() }
        guard let cut = trimmed.lastIndex(where: { $0 == "/" || $0 == "\\" }) else { return String(trimmed) }
        return String(trimmed[trimmed.index(after: cut)...])
    }

    /// The form used for lookups only: lower case, no script extension, no
    /// version suffix, so python3.12 and yarn-4.5.0.cjs both match.
    private static func lookup(_ leaf: String, _ spec: NamingSpec) -> String {
        var name = withoutExtension(leaf, spec).lowercased()
        var end = name.endIndex
        while end > name.startIndex {
            let previous = name[name.index(before: end)]
            guard previous.isASCII, previous.isNumber || previous == "." || previous == "-" || previous == "_" else { break }
            end = name.index(before: end)
        }
        if end > name.startIndex { name = String(name[..<end]) }
        return spec.aliases[name] ?? name
    }
}
