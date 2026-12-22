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

    /// 统计有效（非 `"None"`）的 LT 槽位绑定数。
    var effectiveBindingCount: Int {
        bindings.values.filter { !$0.isEmpty && $0 != "None" }.count
    }
}

/// 浮动键盘单个键帽布局（由 Rust `desk-core::input::keyboard::KeyCap` 统一下发）。
struct KeyboardCapDTO: Codable, Equatable {
    let row: UInt8
    let x: UInt8
    let width: UInt8
    let label: String
}

/// 浮动键盘实时状态帧（由 Rust `desk-core::input::keyboard::KeyboardEvent` 统一下发）。
struct KeyboardFrameDTO: Codable, Equatable {
    let session: UInt64
    let revision: UInt32
    let visible: Bool
    let selected: Int?
    let rightSelected: Int?
    let shift: Bool
    let symbols: Bool
    let blocked: Bool
    let pressed: Bool
    let rightPressed: Bool
    let dualPad: Bool
    let dockBottom: Bool?
    let keys: [KeyboardCapDTO]?
}

/// macOS 常用按键动作预设项（用于 LT 组合键配置面板）。
struct MacActionOption: Identifiable, Equatable {
    let label: String
    let shortLabel: String
    let action: String
    var id: String { action }

    init(label: String, shortLabel: String? = nil, action: String) {
        self.label = label
        self.shortLabel = shortLabel ?? label
        self.action = action
    }

    static let presets: [MacActionOption] = [
        MacActionOption(label: "未绑定（回落基础键位）", shortLabel: "未绑定", action: "None"),
        MacActionOption(label: "Backspace（删除）", shortLabel: "Backspace 删除", action: "Key: Backspace"),
        MacActionOption(label: "Space（空格）", shortLabel: "Space 空格", action: "Key: Space"),
        MacActionOption(label: "切换窗口（Option+Tab）", shortLabel: "Option+Tab 切窗", action: "KeyCombo: LeftAlt+Tab"),
        MacActionOption(label: "切换应用（Cmd+Tab）", shortLabel: "Cmd+Tab 切应用", action: "KeyCombo: LeftWindows+Tab"),
        MacActionOption(label: "复制（Cmd+C）", shortLabel: "Cmd+C 复制", action: "KeyCombo: LeftWindows+C"),
        MacActionOption(label: "粘贴（Cmd+V）", shortLabel: "Cmd+V 粘贴", action: "KeyCombo: LeftWindows+V"),
        MacActionOption(label: "撤销（Cmd+Z）", shortLabel: "Cmd+Z 撤销", action: "KeyCombo: LeftWindows+Z"),
        MacActionOption(label: "关闭标签（Cmd+W）", shortLabel: "Cmd+W 关标签", action: "KeyCombo: LeftWindows+W"),
        MacActionOption(label: "保存（Cmd+S）", shortLabel: "Cmd+S 保存", action: "KeyCombo: LeftWindows+S"),
        MacActionOption(label: "截图（Ctrl+Cmd+A）", shortLabel: "Ctrl+Cmd+A 截图", action: "KeyCombo: LeftControl+LeftWindows+A"),
        MacActionOption(label: "Enter（回车）", shortLabel: "Enter 回车", action: "Key: Return"),
        MacActionOption(label: "Esc（取消）", shortLabel: "Esc 取消", action: "Key: Escape"),
        MacActionOption(label: "Tab", action: "Key: Tab"),
        MacActionOption(label: "右 Option（语音热键）", shortLabel: "右 Option", action: "Key: RightAlt"),
        MacActionOption(label: "右 Ctrl", action: "Key: RightControl"),
        MacActionOption(label: "鼠标左键", action: "MouseButton: Left"),
        MacActionOption(label: "鼠标右键", action: "MouseButton: Right"),
        MacActionOption(label: "鼠标中键", action: "MouseButton: Middle"),
        MacActionOption(label: "方向键 上", action: "Key: Up"),
        MacActionOption(label: "方向键 下", action: "Key: Down"),
        MacActionOption(label: "方向键 左", action: "Key: Left"),
        MacActionOption(label: "方向键 右", action: "Key: Right"),
        MacActionOption(label: "PageUp（上翻页）", shortLabel: "PageUp", action: "Key: PageUp"),
        MacActionOption(label: "PageDown（下翻页）", shortLabel: "PageDown", action: "Key: PageDown"),
        MacActionOption(label: "音量+", action: "Key: VolumeUp"),
        MacActionOption(label: "音量-", action: "Key: VolumeDown"),
        MacActionOption(label: "静音", action: "Key: VolumeMute"),
        MacActionOption(label: "全局工具（Option+Space）", shortLabel: "Opt+Space 工具", action: "KeyCombo: LeftAlt+Space"),
        MacActionOption(label: "切换浮动键盘", shortLabel: "浮动键盘", action: "SystemAction: ToggleTouchKeyboard"),
        MacActionOption(label: "切换键盘双板模式", shortLabel: "键盘双板模式", action: "SystemAction: ToggleKeyboardDualPad"),
        MacActionOption(label: "切换麦克风", shortLabel: "切换麦克风", action: "SystemAction: CycleMicrophone"),
    ]

    static func displayLabel(for action: String?) -> String {
        guard let action, !action.isEmpty, action != "None" else {
            return "未绑定"
        }
        return presets.first(where: { $0.action == action })?.shortLabel ?? action
    }
}

/// LT 组合键面板展示的 8 个常用手柄槽位。
struct LeftTriggerSlotSpec: Identifiable {
    let canonicalButton: String
    let title: String
    var id: String { canonicalButton }

    static let all: [LeftTriggerSlotSpec] = [
        LeftTriggerSlotSpec(canonicalButton: "South", title: "LT + A（South）"),
        LeftTriggerSlotSpec(canonicalButton: "East", title: "LT + B（East）"),
        LeftTriggerSlotSpec(canonicalButton: "West", title: "LT + X（West）"),
        LeftTriggerSlotSpec(canonicalButton: "North", title: "LT + Y（North）"),
        LeftTriggerSlotSpec(canonicalButton: "DPadUp", title: "LT + 十字键 上"),
        LeftTriggerSlotSpec(canonicalButton: "DPadDown", title: "LT + 十字键 下"),
        LeftTriggerSlotSpec(canonicalButton: "DPadLeft", title: "LT + 十字键 左"),
        LeftTriggerSlotSpec(canonicalButton: "DPadRight", title: "LT + 十字键 右"),
    ]

    static let defaultBindings: [(button: String, action: String)] = [
        ("East", "Key: Backspace"),
        ("South", "Key: Space"),
        ("North", "KeyCombo: LeftAlt+Tab"),
    ]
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
    var keyboardDualPad: Bool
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
    case keyboard(KeyboardFrameDTO)
    case keyboardMode(dualPad: Bool, message: String)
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
    let state: KeyboardFrameDTO?
    let dualPad: Bool?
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
        case "keyboardMode":
            return .keyboardMode(dualPad: dualPad ?? false, message: message ?? "")
        case "keyboard":
            if let state {
                return .keyboard(state)
            }
            return .unknown(raw: raw)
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
