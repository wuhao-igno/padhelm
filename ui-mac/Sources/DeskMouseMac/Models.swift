import Foundation

/// 引擎运行时状态（与 `desk-core::runtime::RuntimeStatus` JSON camelCase 字段 1:1 对齐）。
struct RuntimeStatusDTO: Codable, Equatable {
    let pid: UInt32
    let updatedAtUtc: String
    let state: String
    let steamState: String
    let controllerName: String
    let foregroundElevated: Bool
    let configPath: String
    let bindingsCount: Int
    let inputBackend: String
    let inputBackendName: String
    let virtualHidReady: Bool
    let virtualHidVersion: String?
    let fallbackReason: String?
    let lastMessage: String?

    var localizedState: String {
        switch state {
        case "Active": return "运行中"
        case "YieldedToSteam": return "已礼让 Steam"
        case "Paused": return "已暂停"
        case "NoController": return "等待手柄连接"
        case "Error": return "异常"
        default: return state
        }
    }

    var localizedSteamState: String {
        switch steamState {
        case "NoSteam": return "未运行"
        case "SteamIdle": return "运行中（空闲）"
        case "InGame": return "游戏中"
        default: return steamState
        }
    }
}

/// 左扳机组合键修饰层配置（与 `config.json` 对齐）。
struct LeftTriggerHoldDTO: Codable, Equatable {
    var enabled: Bool
    var enterThreshold: Double
    var exitThreshold: Double
    var fallthroughToBase: Bool
    var bindings: [String: String]
}

struct RadialItem: Codable, Equatable {
    let id: String
    let label: String
    let action: String
}
struct InputDevice: Codable, Identifiable {
    let id: String
    let name: String
    let isDefault: Bool
}
struct RightTrigger: Codable, Equatable {
    struct Menu: Codable, Equatable {
        let items: [RadialItem]
        let microphoneIds: [String]
        let rotationOffsetDegrees: Double
    }
    let enabled: Bool
    let radialMenu: Menu
}

/// `desk-daemon config get --json` 返回的完整配置体。
struct AppConfigDTO: Codable, Equatable {
    var schemaVersion: Int
    var autoStart: Bool
    var steamCoexistenceMode: String
    var mouseSensitivity: Double
    var mouseDeadzone: Double
    var scrollSensitivity: Double
    var invertVerticalScroll: Bool
    var invertHorizontalScroll: Bool
    var trackpadHapticsEnabled: Bool
    var trackpadHapticsStrength: String
    var bindings: [String: String]
    var leftTriggerHold: LeftTriggerHoldDTO
    var rightTriggerHold: RightTrigger
}

/// `desk-daemon sync-steam` 返回摘要。
struct SteamSyncResultDTO: Codable {
    let ok: Bool
    let mode: String?
    let dryRun: Bool?
    let written: Bool?
    let verified: Bool?
    let targetPath: String?
    let diffSummary: String?
    let warnings: [String]?
    let error: String?
}

/// `desk-daemon autostart status --json` 返回摘要。
struct AutoStartStatusDTO: Codable {
    let ok: Bool
    let enabled: Bool?
    let taskName: String?
    let exePath: String?
    let error: String?
}

/// `desk-daemon daemon --control-stdin` stdout NDJSON 单行事件。
enum DaemonControlEvent {
    case ready(pid: UInt32, version: String)
    case status(RuntimeStatusDTO)
    case log(level: String, message: String)
    case radial(action: String, sessionId: UInt64, activeIndex: Int, items: [RadialItem])
    case microphone(Bool, String)
    case unknown(raw: String)
}

/// NDJSON 原始解码容器。
struct RawControlEventEnvelope: Decodable {
    let event: String
    let pid: UInt32?
    let version: String?
    let status: RuntimeStatusDTO?
    let level: String?
    let message: String?
    let action: String?
    let sessionId: UInt64?
    let activeIndex: Int?
    let items: [RadialItem]?
    let ok: Bool?

    func toEvent(raw: String) -> DaemonControlEvent {
        switch event {
        case "ready":
            return .ready(pid: pid ?? 0, version: version ?? "")
        case "status":
            if let status {
                return .status(status)
            }
            return .unknown(raw: raw)
        case "log":
            return .log(level: level ?? "info", message: message ?? "")
        case "microphone": return .microphone(ok ?? false, message ?? "")
        case "radial":
            return .radial(
                action: action ?? "",
                sessionId: sessionId ?? 0,
                activeIndex: activeIndex ?? -1, items: items ?? []
            )
        default:
            return .unknown(raw: raw)
        }
    }
}

/// 运行日志条目（界面仅保留最近 50 条内存记录）。
struct LogEntry: Identifiable, Equatable {
    let id = UUID()
    let timestamp: Date
    let level: String
    let message: String
}

/// macOS 隐私权限快照。
struct MacPermissionSnapshot: Equatable {
    let accessibilityGranted: Bool
    let inputMonitoringGranted: Bool

    var allGranted: Bool {
        accessibilityGranted && inputMonitoringGranted
    }
}
