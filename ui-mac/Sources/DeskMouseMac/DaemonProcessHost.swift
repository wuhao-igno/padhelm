import Foundation

/// 定位内嵌或开发期的 `desk-daemon` 原生二进制路径。
enum DaemonBinaryLocator {
    static func resolveDaemonURL() -> URL? {
        let fm = FileManager.default
        var candidates: [URL] = []

        // 1) .app/Contents/MacOS/desk-daemon（与 DeskMouseMac 同目录）
        if let exeDir = Bundle.main.executableURL?.deletingLastPathComponent() {
            candidates.append(exeDir.appendingPathComponent("desk-daemon"))
        }

        // 2) 开发期 `swift run`：向上查找仓库内的 core-rs/target/release/desk-daemon
        let cwd = URL(fileURLWithPath: fm.currentDirectoryPath)
        candidates.append(cwd.appendingPathComponent("../core-rs/target/release/desk-daemon").standardized)
        candidates.append(cwd.appendingPathComponent("../core-rs/target/debug/desk-daemon").standardized)
        candidates.append(cwd.appendingPathComponent("core-rs/target/release/desk-daemon").standardized)

        // 3) 环境变量显式覆盖
        if let envPath = ProcessInfo.processInfo.environment["DESK_DAEMON_BIN"], !envPath.isEmpty {
            candidates.insert(URL(fileURLWithPath: envPath), at: 0)
        }

        for url in candidates where fm.isExecutableFile(atPath: url.path) {
            return url
        }
        return nil
    }
}

/// 零 FFI 托管 `desk-daemon daemon --control-stdin` 的子进程宿主。
///
/// 通过标准流双向 NDJSON 通信：
/// - 下行命令：`pause` / `resume` / `reload` / `yield` / `keyboardEnable` / `keyboardToggle` / `keyboard` / `shutdown`；
/// - 上行事件：`ready` / `status` / `radial` / `keyboard` / `microphone` / `log`；
/// - 宿主退出或关闭 `stdin` 管道时，守护进程遇 EOF 自动优雅释放按键与手柄。
final class DaemonProcessHost {
    var onEvent: ((DaemonControlEvent) -> Void)?
    var onExit: ((Int32) -> Void)?

    private let lock = NSLock()
    private var process: Process?
    private var stdinHandle: FileHandle?
    private var isStopping = false
    private let decoder = JSONDecoder()

    /// 启动守护子进程。
    func start() throws {
        lock.lock()
        defer { lock.unlock() }

        if process?.isRunning == true {
            return
        }
        guard let daemonURL = DaemonBinaryLocator.resolveDaemonURL() else {
            throw NSError(
                domain: "DeskMouseMac",
                code: 1,
                userInfo: [
                    NSLocalizedDescriptionKey: "未找到 desk-daemon 二进制，请先运行 scripts/build-mac.sh 编译。"
                ]
            )
        }

        let proc = Process()
        proc.executableURL = daemonURL
        proc.arguments = ["daemon", "--control-stdin"]

        let stdinPipe = Pipe()
        let stdoutPipe = Pipe()
        let stderrPipe = Pipe()
        proc.standardInput = stdinPipe
        proc.standardOutput = stdoutPipe
        proc.standardError = stderrPipe

        isStopping = false
        proc.terminationHandler = { [weak self] finished in
            guard let self else { return }
            self.lock.lock()
            let stopping = self.isStopping
            self.process = nil
            self.stdinHandle = nil
            self.lock.unlock()

            if !stopping {
                self.onExit?(finished.terminationStatus)
            }
        }

        try proc.run()
        self.process = proc
        self.stdinHandle = stdinPipe.fileHandleForWriting

        startReaderThread(handle: stdoutPipe.fileHandleForReading, isStderr: false)
        startReaderThread(handle: stderrPipe.fileHandleForReading, isStderr: true)
    }

    /// 优雅停止守护子进程：发送 `shutdown` → 关闭 `stdin`（触发 EOF 兜底）→ 超时兜底终止。
    func stop() {
        lock.lock()
        isStopping = true
        let proc = process
        let stdin = stdinHandle
        stdinHandle = nil
        lock.unlock()

        if let stdin {
            if let data = "{\"cmd\":\"shutdown\"}\n".data(using: .utf8) {
                try? stdin.write(contentsOf: data)
            }
            try? stdin.close()
        }

        guard let proc else { return }
        let deadline = Date().addingTimeInterval(1.5)
        while proc.isRunning && Date() < deadline {
            Thread.sleep(forTimeInterval: 0.05)
        }
        if proc.isRunning {
            proc.terminate()
        }

        lock.lock()
        process = nil
        lock.unlock()
    }

    func sendPause() { sendRawCommand("{\"cmd\":\"pause\"}") }
    func sendResume() { sendRawCommand("{\"cmd\":\"resume\"}") }
    func sendReload() { sendRawCommand("{\"cmd\":\"reload\"}") }
    func sendYield(active: Bool) {
        sendRawCommand("{\"cmd\":\"yield\",\"active\":\(active ? "true" : "false")}")
    }
    func sendKeyboardEnable() { sendRawCommand("{\"cmd\":\"keyboardEnable\"}") }
    func sendKeyboardToggle() { sendRawCommand("{\"cmd\":\"keyboardToggle\"}") }

    func sendKeyboardReady(session: UInt64, revision: UInt32) {
        sendRawCommand("{\"cmd\":\"keyboard\",\"session\":\(session),\"revision\":\(revision),\"action\":\"ready\",\"foreground\":0}")
    }

    func sendKeyboardDismiss(session: UInt64, revision: UInt32) {
        sendRawCommand("{\"cmd\":\"keyboard\",\"session\":\(session),\"revision\":\(revision),\"action\":\"dismiss\",\"foreground\":0}")
    }

    func sendKeyboardToggleDock(session: UInt64, revision: UInt32) {
        sendRawCommand("{\"cmd\":\"keyboard\",\"session\":\(session),\"revision\":\(revision),\"action\":\"toggleDock\",\"foreground\":0}")
    }

    func sendKeyboardFallback(session: UInt64, revision: UInt32) {
        sendRawCommand("{\"cmd\":\"keyboard\",\"session\":\(session),\"revision\":\(revision),\"action\":\"fallback\",\"foreground\":0}")
    }

    func sendKeyboardKey(session: UInt64, revision: UInt32, keyId: Int, foreground: Int64) {
        sendRawCommand("{\"cmd\":\"keyboard\",\"session\":\(session),\"revision\":\(revision),\"action\":{\"key\":\(keyId)},\"foreground\":\(foreground)}")
    }

    func sendKeyboardKeyDown(session: UInt64, revision: UInt32, keyId: Int, foreground: Int64) {
        sendRawCommand("{\"cmd\":\"keyboard\",\"session\":\(session),\"revision\":\(revision),\"action\":{\"keyDown\":\(keyId)},\"foreground\":\(foreground)}")
    }

    func sendKeyboardCancelPress(session: UInt64, revision: UInt32) {
        sendRawCommand("{\"cmd\":\"keyboard\",\"session\":\(session),\"revision\":\(revision),\"action\":\"cancelPress\",\"foreground\":0}")
    }

    private func sendRawCommand(_ jsonLine: String) {
        lock.lock()
        let handle = stdinHandle
        lock.unlock()

        guard let handle, let data = (jsonLine + "\n").data(using: .utf8) else {
            return
        }
        try? handle.write(contentsOf: data)
    }

    private func startReaderThread(handle: FileHandle, isStderr: Bool) {
        let thread = Thread { [weak self] in
            var buffer = Data()
            while true {
                let chunk = handle.availableData
                if chunk.isEmpty {
                    break
                }
                buffer.append(chunk)
                while let newlineRange = buffer.range(of: Data([0x0A])) {
                    let lineData = buffer.subdata(in: buffer.startIndex..<newlineRange.lowerBound)
                    buffer.removeSubrange(buffer.startIndex...newlineRange.lowerBound)
                    guard let line = String(data: lineData, encoding: .utf8)?
                        .trimmingCharacters(in: .whitespacesAndNewlines),
                          !line.isEmpty
                    else {
                        continue
                    }
                    self?.handleLine(line, isStderr: isStderr)
                }
            }
        }
        thread.name = isStderr ? "desk-daemon-stderr" : "desk-daemon-stdout"
        thread.start()
    }

    private func handleLine(_ line: String, isStderr: Bool) {
        if isStderr {
            onEvent?(.log(level: "warn", message: line))
            return
        }
        if let data = line.data(using: .utf8),
           let env = try? decoder.decode(RawControlEventEnvelope.self, from: data)
        {
            onEvent?(env.toEvent(raw: line))
        } else {
            onEvent?(.unknown(raw: line))
        }
    }
}
