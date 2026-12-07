import Foundation
import Darwin

/// Thin wrappers over the Mach and libproc calls the monitor depends on.
/// All of these are safe to call from a background thread.
nonisolated enum Probes {
    // MARK: Virtual memory

    struct VMSample: Sendable {
        var pageSize: UInt64
        var totalBytes: UInt64
        var wiredBytes: UInt64
        var compressedBytes: UInt64
        var appBytes: UInt64
        var cachedBytes: UInt64
        var freeBytes: UInt64
        var pageInsBytes: UInt64
        var pageOutsBytes: UInt64
        /// Running totals since boot of memory squeezed into and unpacked from
        /// the compressor, and read from and written to swap.
        var compressionsBytes: UInt64 = 0
        var decompressionsBytes: UInt64 = 0
        var swapInsBytes: UInt64 = 0
        var swapOutsBytes: UInt64 = 0

        var usedBytes: UInt64 { wiredBytes + compressedBytes + appBytes }

        /// Memory apps can have: everything but what the kernel has wired down.
        var headroomBytes: UInt64 { totalBytes > wiredBytes ? totalBytes - wiredBytes : 0 }
    }

    /// The 1, 5 and 15 minute load averages.
    nonisolated static func loadAverage() -> (one: Double, five: Double, fifteen: Double)? {
        var loads = [Double](repeating: 0, count: 3)
        guard getloadavg(&loads, 3) == 3 else { return nil }
        return (loads[0], loads[1], loads[2])
    }

    nonisolated static func vmSample() -> VMSample? {
        var stats = vm_statistics64()
        var count = UInt32(MemoryLayout<vm_statistics64>.size / MemoryLayout<integer_t>.size)
        let rc = withUnsafeMutablePointer(to: &stats) { ptr in
            ptr.withMemoryRebound(to: integer_t.self, capacity: Int(count)) { raw in
                host_statistics64(mach_host_self(), HOST_VM_INFO64, raw, &count)
            }
        }
        guard rc == KERN_SUCCESS else { return nil }

        var page: vm_size_t = 0
        guard host_page_size(mach_host_self(), &page) == KERN_SUCCESS else { return nil }
        let ps = UInt64(page)

        let purgeable = UInt64(stats.purgeable_count)
        let external = UInt64(stats.external_page_count)
        let internalPages = UInt64(stats.internal_page_count)

        return VMSample(
            pageSize: ps,
            totalBytes: ProcessInfo.processInfo.physicalMemory,
            wiredBytes: UInt64(stats.wire_count) * ps,
            compressedBytes: UInt64(stats.compressor_page_count) * ps,
            appBytes: internalPages.subtractingReportingOverflow(purgeable).partialValue * ps,
            cachedBytes: (external + purgeable) * ps,
            freeBytes: UInt64(stats.free_count + stats.speculative_count) * ps,
            pageInsBytes: UInt64(stats.pageins) * ps,
            pageOutsBytes: UInt64(stats.pageouts) * ps,
            compressionsBytes: UInt64(stats.compressions) * ps,
            decompressionsBytes: UInt64(stats.decompressions) * ps,
            swapInsBytes: UInt64(stats.swapins) * ps,
            swapOutsBytes: UInt64(stats.swapouts) * ps
        )
    }

    struct SwapSample: Sendable {
        var total: UInt64
        var used: UInt64
        var encrypted: Bool
    }

    nonisolated static func swapSample() -> SwapSample? {
        var usage = xsw_usage()
        var size = MemoryLayout<xsw_usage>.size
        guard sysctlbyname("vm.swapusage", &usage, &size, nil, 0) == 0 else { return nil }
        return SwapSample(total: usage.xsu_total, used: usage.xsu_used, encrypted: usage.xsu_encrypted != 0)
    }

    /// Cumulative CPU ticks across every core. Usage is the busy share of the
    /// ticks between two samples.
    struct CPUTicks: Sendable {
        var busy: UInt64
        var total: UInt64

        func usage(since earlier: CPUTicks) -> Double? {
            guard total > earlier.total, busy >= earlier.busy else { return nil }
            return min(Double(busy - earlier.busy) / Double(total - earlier.total), 1)
        }
    }

    nonisolated static func cpuTicks() -> CPUTicks? {
        var info = host_cpu_load_info()
        var count = mach_msg_type_number_t(MemoryLayout<host_cpu_load_info_data_t>.size / MemoryLayout<integer_t>.size)
        let rc = withUnsafeMutablePointer(to: &info) { ptr in
            ptr.withMemoryRebound(to: integer_t.self, capacity: Int(count)) {
                host_statistics(mach_host_self(), HOST_CPU_LOAD_INFO, $0, &count)
            }
        }
        guard rc == KERN_SUCCESS else { return nil }
        let user = UInt64(info.cpu_ticks.0)
        let system = UInt64(info.cpu_ticks.1)
        let idle = UInt64(info.cpu_ticks.2)
        let nice = UInt64(info.cpu_ticks.3)
        return CPUTicks(busy: user + system + nice, total: user + system + idle + nice)
    }

    /// Kernel memory pressure: 1 normal, 2 warning, 4 critical.
    enum Pressure: Int, Sendable, Comparable, Codable {
        case normal = 1, warning = 2, critical = 4
        static func < (a: Self, b: Self) -> Bool { a.rawValue < b.rawValue }

        var label: String {
            switch self {
            case .normal: "Chillin"
            case .warning: "Getting cooked"
            case .critical: "Fully cooked"
            }
        }
    }

    nonisolated static func pressure() -> Pressure {
        var value: Int32 = 0
        var size = MemoryLayout<Int32>.size
        guard sysctlbyname("kern.memorystatus_vm_pressure_level", &value, &size, nil, 0) == 0 else {
            return .normal
        }
        return Pressure(rawValue: Int(value)) ?? .normal
    }

    // MARK: Processes

    struct RawProcess: Sendable {
        var pid: pid_t
        var ppid: pid_t
        var uid: uid_t
        var name: String
        var execPath: String?
        /// `phys_footprint` where readable, otherwise resident size from `ps`.
        var memoryBytes: UInt64
        /// True when the figure is a resident-size fallback rather than a footprint.
        var memoryIsApproximate: Bool
        /// Cumulative CPU nanoseconds, or nil when not readable.
        var cpuNanos: UInt64?
        var startedAt: Date
        /// The same start time to the microsecond, which identifies the process
        /// exactly where `startedAt` could round.
        var startMicros: UInt64
        /// What a runtime runs, such as chrome-devtools-mcp for node. Nil when
        /// the executable's own name is best. See `ProcessNamer`.
        var label: String? = nil
    }

    nonisolated static func micros(_ time: timeval) -> UInt64 {
        UInt64(max(time.tv_sec, 0)) * 1_000_000 + UInt64(max(time.tv_usec, 0))
    }

    /// Start time of the process holding `pid` right now, or nil when no
    /// process does. Compared against a `ProcessRef` before any signal is sent.
    nonisolated static func startTime(of pid: pid_t) -> UInt64? {
        guard pid > 0 else { return nil }
        var info = kinfo_proc()
        var size = MemoryLayout<kinfo_proc>.stride
        var mib: [Int32] = [CTL_KERN, KERN_PROC, KERN_PROC_PID, pid]
        guard sysctl(&mib, 4, &info, &size, nil, 0) == 0, size > 0, info.kp_proc.p_pid == pid else {
            return nil
        }
        return micros(info.kp_proc.p_un.__p_starttime)
    }

    nonisolated static func processList() -> [RawProcess] {
        var mib: [Int32] = [CTL_KERN, KERN_PROC, KERN_PROC_ALL, 0]
        var size = 0
        guard sysctl(&mib, 4, nil, &size, nil, 0) == 0, size > 0 else { return [] }

        let stride = MemoryLayout<kinfo_proc>.stride
        let capacity = size / stride + 64
        var buffer = [kinfo_proc](repeating: kinfo_proc(), count: capacity)
        size = capacity * stride
        guard sysctl(&mib, 4, &buffer, &size, nil, 0) == 0 else { return [] }

        let count = min(size / stride, capacity)
        let fallback = residentSizeFallback()
        var out: [RawProcess] = []
        out.reserveCapacity(count)
        var live: [(pid: pid_t, started: TimeInterval)] = []
        live.reserveCapacity(count)

        for index in 0..<count {
            let entry = buffer[index]
            let pid = entry.kp_proc.p_pid
            guard pid > 0 else { continue }

            let comm = withUnsafePointer(to: entry.kp_proc.p_comm) {
                String(cString: UnsafeRawPointer($0).assumingMemoryBound(to: CChar.self))
            }
            let path = execPath(pid)
            let usage = resourceUsage(pid)
            let seconds = TimeInterval(entry.kp_proc.p_un.__p_starttime.tv_sec)
            let micros = TimeInterval(entry.kp_proc.p_un.__p_starttime.tv_usec) / 1_000_000
            live.append((pid, seconds + micros))
            // Apps are named by their bundle; only tools outside one, and an
            // editor's plugin helper running a language server, are named by
            // what they run.
            let label = path.flatMap { $0.contains(".app/") && !ProcessNamer.wantsArguments($0) ? nil : $0 }.flatMap {
                ProcessArguments.label(pid: pid, started: seconds + micros, executable: $0)
            }

            out.append(RawProcess(
                pid: pid,
                ppid: entry.kp_eproc.e_ppid,
                uid: entry.kp_eproc.e_ucred.cr_uid,
                name: path.map { ($0 as NSString).lastPathComponent } ?? comm,
                execPath: path,
                memoryBytes: usage?.footprint ?? fallback[pid] ?? 0,
                memoryIsApproximate: usage == nil,
                cpuNanos: usage.map { $0.userNanos + $0.systemNanos },
                startedAt: Date(timeIntervalSince1970: seconds + micros),
                startMicros: Self.micros(entry.kp_proc.p_un.__p_starttime),
                label: label
            ))
        }
        ProcessArguments.keep(only: live)
        return out
    }

    nonisolated static func execPath(_ pid: pid_t) -> String? {
        var buffer = [CChar](repeating: 0, count: 4 * Int(MAXPATHLEN))
        let written = proc_pidpath(pid, &buffer, UInt32(buffer.count))
        guard written > 0 else { return nil }
        return String(cString: buffer)
    }

    private struct Usage {
        var footprint: UInt64
        var userNanos: UInt64
        var systemNanos: UInt64
    }

    /// `rusage_info_t` is declared `void *`, but the call expects the address of the
    /// struct itself rather than a pointer to a pointer. Rebinding keeps that honest.
    private nonisolated static func resourceUsage(_ pid: pid_t) -> Usage? {
        var info = rusage_info_v4()
        let slots = MemoryLayout<rusage_info_v4>.size / MemoryLayout<rusage_info_t?>.size
        let rc = withUnsafeMutablePointer(to: &info) { ptr in
            ptr.withMemoryRebound(to: rusage_info_t?.self, capacity: slots) {
                proc_pid_rusage(pid, RUSAGE_INFO_V4, $0)
            }
        }
        guard rc == 0, info.ri_phys_footprint > 0 else { return nil }
        return Usage(
            footprint: info.ri_phys_footprint,
            userNanos: info.ri_user_time,
            systemNanos: info.ri_system_time
        )
    }

    /// Root-owned processes refuse `proc_pid_rusage` without elevated privileges.
    /// One `ps` call per refresh fills those gaps with resident size.
    private nonisolated static func residentSizeFallback() -> [pid_t: UInt64] {
        guard let output = Shell.run("/bin/ps", ["-axo", "pid=,rss="]) else { return [:] }
        var map: [pid_t: UInt64] = [:]
        for line in output.split(separator: "\n") {
            let parts = line.split(separator: " ", omittingEmptySubsequences: true)
            guard parts.count >= 2, let pid = pid_t(parts[0]), let kb = UInt64(parts[1]) else { continue }
            map[pid] = kb * 1024
        }
        return map
    }

    /// Working directory of a process. Used to tell a live dev server's cache
    /// apart from an abandoned one before offering it for deletion.
    nonisolated static func workingDirectory(_ pid: pid_t) -> String? {
        var info = proc_vnodepathinfo()
        let size = Int32(MemoryLayout<proc_vnodepathinfo>.size)
        let rc = withUnsafeMutablePointer(to: &info) { proc_pidinfo(pid, PROC_PIDVNODEPATHINFO, 0, $0, size) }
        guard rc > 0 else { return nil }
        let path = withUnsafePointer(to: info.pvi_cdir.vip_path) {
            String(cString: UnsafeRawPointer($0).assumingMemoryBound(to: CChar.self))
        }
        return path.isEmpty ? nil : path
    }

    /// Working directory of every readable process under `home`, used to protect
    /// a cache that a live dev server is still writing to.
    nonisolated static func liveWorkingDirectories(home: String) -> [String: String] {
        var map: [String: String] = [:]
        for process in processList() {
            guard let cwd = workingDirectory(process.pid), cwd.hasPrefix(home) else { continue }
            map[cwd] = process.name
        }
        return map
    }

    /// The process working inside `projectRoot`, if any.
    nonisolated static func holder(of projectRoot: String, in live: [String: String]) -> String? {
        live.first { $0.key == projectRoot || $0.key.hasPrefix(projectRoot + "/") }?.value
    }

    // MARK: Disk

    struct DiskSample: Sendable {
        var total: UInt64
        var available: UInt64
        var used: UInt64 { total > available ? total - available : 0 }
    }

    nonisolated static func diskSample(at url: URL = URL(fileURLWithPath: NSHomeDirectory())) -> DiskSample? {
        let keys: Set<URLResourceKey> = [.volumeTotalCapacityKey, .volumeAvailableCapacityForImportantUsageKey]
        guard let values = try? url.resourceValues(forKeys: keys),
              let total = values.volumeTotalCapacity,
              let available = values.volumeAvailableCapacityForImportantUsage
        else { return nil }
        return DiskSample(total: UInt64(total), available: UInt64(max(available, 0)))
    }

    // MARK: Machine

    nonisolated static func sysctlInt(_ name: String) -> Int? {
        var value: Int64 = 0
        var size = MemoryLayout<Int64>.size
        guard sysctlbyname(name, &value, &size, nil, 0) == 0 else { return nil }
        return size == MemoryLayout<Int32>.size ? Int(Int32(truncatingIfNeeded: value)) : Int(value)
    }

    nonisolated static func sysctlString(_ name: String) -> String? {
        var size = 0
        guard sysctlbyname(name, nil, &size, nil, 0) == 0, size > 0 else { return nil }
        var buffer = [UInt8](repeating: 0, count: size)
        guard sysctlbyname(name, &buffer, &size, nil, 0) == 0 else { return nil }
        return String(decoding: buffer.prefix { $0 != 0 }, as: UTF8.self)
    }

    /// The hardware facts tuning works from. Wired memory stands in for what
    /// apps can never use: the kernel and graphics memory carved out of RAM.
    nonisolated static func machineProfile() -> MachineProfile {
        let gib = 1_073_741_824.0
        let hybrid = (sysctlInt("hw.nperflevels") ?? 1) > 1
        let performance = (hybrid ? sysctlInt("hw.perflevel0.physicalcpu") : nil)
            ?? sysctlInt("hw.physicalcpu") ?? ProcessInfo.processInfo.activeProcessorCount
        return MachineProfile(
            ramGB: Double(ProcessInfo.processInfo.physicalMemory) / gib,
            reservedGB: Double(vmSample()?.wiredBytes ?? 0) / gib,
            performanceCores: performance,
            efficiencyCores: hybrid ? sysctlInt("hw.perflevel1.physicalcpu") ?? 0 : 0,
            diskGB: Double(diskSample()?.total ?? 0) / gib,
            onBattery: BatteryProbe.read()?.state == .onBattery,
            isArm: sysctlInt("hw.optional.arm64") == 1,
            model: sysctlString("hw.model") ?? "Mac"
        )
    }
}
