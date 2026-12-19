import Foundation

/// 通过短命 CLI 子进程（`desk-daemon <subcommand> --json`）执行配置与 Steam 同步操作（零 FFI）。
final class DaemonCliClient {
    private let decoder = JSONDecoder()

    enum CliError: LocalizedError {
        case binaryNotFound
        case executionFailed(code: Int32, detail: String)
        case decodeFailed(String)

        var errorDescription: String? {
            switch self {
            case .binaryNotFound:
                return "未找到 desk-daemon 可执行文件。"
            case .executionFailed(let code, let detail):
                return "desk-daemon 返回退出码 \(code)：\(detail)"
            case .decodeFailed(let detail):
                return "解析 desk-daemon JSON 输出失败：\(detail)"
            }
        }
    }

    func getConfig() async throws -> AppConfigDTO {
        let data = try await runJsonCommand(["config", "get", "--json"])
        return try decode(AppConfigDTO.self, from: data)
    }

    func setConfig(key: String, value: String) async throws -> AppConfigDTO {
        let data = try await runJsonCommand(["config", "set", key, value, "--json"])
        struct Wrapper: Decodable { let config: AppConfigDTO }
        return try decode(Wrapper.self, from: data).config
    }

    func bindButton(button: String, action: String, layer: String = "base") async throws -> AppConfigDTO {
        var args = ["config", "bind", button, action]
        if layer != "base" {
            args.append(contentsOf: ["--layer", layer])
        }
        args.append("--json")
        let data = try await runJsonCommand(args)
        struct Wrapper: Decodable { let config: AppConfigDTO }
        return try decode(Wrapper.self, from: data).config
    }

    func editRadial(_ args: [String]) async throws -> AppConfigDTO {
        struct Response: Decodable { let config: AppConfigDTO }
        let data = try await runJsonCommand(args + ["--json"])
        return try decode(Response.self, from: data).config
    }

    func presets() async throws -> [RadialItem] {
        struct Response: Decodable { let presets: [RadialItem] }
        let data = try await runJsonCommand(["radial", "presets", "--json"])
        return try decode(Response.self, from: data).presets
    }

    func microphones() async throws -> [InputDevice] {
        struct Response: Decodable { let devices: [InputDevice] }
        let data = try await runJsonCommand(["mic", "list", "--json"])
        return try decode(Response.self, from: data).devices
    }

    func cycleMicrophone() async throws -> InputDevice {
        struct Response: Decodable { let device: InputDevice }
        let data = try await runJsonCommand(["mic", "cycle", "--json"])
        return try decode(Response.self, from: data).device
    }

    func resetConfig() async throws -> AppConfigDTO {
        let data = try await runJsonCommand(["config", "reset", "--json"])
        struct Wrapper: Decodable { let config: AppConfigDTO }
        return try decode(Wrapper.self, from: data).config
    }

    func syncSteam(mode: String, apply: Bool) async throws -> SteamSyncResultDTO {
        let args = [
            "sync-steam",
            apply ? "--apply" : "--dry-run",
            "--mode",
            mode,
            "--json",
        ]
        let data = try await runJsonCommand(args)
        return try decode(SteamSyncResultDTO.self, from: data)
    }

    func getAutoStartStatus() async throws -> AutoStartStatusDTO {
        let data = try await runJsonCommand(["autostart", "status", "--json"])
        return try decode(AutoStartStatusDTO.self, from: data)
    }

    func setAutoStart(enabled: Bool) async throws -> AutoStartStatusDTO {
        var args = ["autostart", enabled ? "on" : "off"]
        if let exePath = Bundle.main.executableURL?.path {
            args.append(contentsOf: ["--exe", exePath])
        }
        args.append("--json")
        let data = try await runJsonCommand(args)
        return try decode(AutoStartStatusDTO.self, from: data)
    }

    private func decode<T: Decodable>(_ type: T.Type, from data: Data) throws -> T {
        do {
            return try decoder.decode(type, from: data)
        } catch {
            let preview = String(data: data, encoding: .utf8) ?? ""
            throw CliError.decodeFailed("\(error.localizedDescription)（原始输出：\(preview.prefix(200))）")
        }
    }

    private func runJsonCommand(_ arguments: [String]) async throws -> Data {
        guard let daemonURL = DaemonBinaryLocator.resolveDaemonURL() else {
            throw CliError.binaryNotFound
        }

        return try await withCheckedThrowingContinuation { continuation in
            DispatchQueue.global(qos: .userInitiated).async {
                let proc = Process()
                proc.executableURL = daemonURL
                proc.arguments = arguments

                let stdoutPipe = Pipe()
                let stderrPipe = Pipe()
                proc.standardOutput = stdoutPipe
                proc.standardError = stderrPipe

                do {
                    try proc.run()
                } catch {
                    continuation.resume(throwing: error)
                    return
                }

                let stdoutData = stdoutPipe.fileHandleForReading.readDataToEndOfFile()
                let stderrData = stderrPipe.fileHandleForReading.readDataToEndOfFile()
                proc.waitUntilExit()

                if proc.terminationStatus != 0 {
                    let stderrText = String(data: stderrData, encoding: .utf8)?
                        .trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
                    let stdoutText = String(data: stdoutData, encoding: .utf8)?
                        .trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
                    let detail = stderrText.isEmpty ? stdoutText : stderrText
                    continuation.resume(
                        throwing: CliError.executionFailed(
                            code: proc.terminationStatus,
                            detail: detail
                        )
                    )
                    return
                }
                continuation.resume(returning: stdoutData)
            }
        }
    }
}
