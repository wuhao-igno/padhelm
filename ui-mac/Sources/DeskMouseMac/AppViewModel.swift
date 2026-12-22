import AppKit
import ApplicationServices
import Combine
import Foundation
import IOKit.hid

/// macOS 菜单栏与设置窗口共享状态源（零 FFI 驱动 `DaemonProcessHost` + `DaemonCliClient`）。
@MainActor
final class AppViewModel: ObservableObject {
    @Published var runtimeStatus: RuntimeStatusDTO?
    @Published var config: AppConfigDTO?
    @Published var permissions = MacPermissionSnapshot(
        accessibilityGranted: false,
        inputMonitoringGranted: false
    )
    @Published var autoStartEnabled = false
    @Published var daemonReadyVersion: String?
    @Published var lastErrorBanner: String?
    @Published var lastActionNotice: String?
    @Published var logs: [LogEntry] = []

    @Published var presets: [RadialItem] = []
    @Published var devices: [InputDevice] = []
    @Published var radialBusy = false
    @Published var leftLayerBusy = false
    @Published var keyboardVisible = false
    private let overlay = RadialOverlay()
    private var keyboardOverlay: KeyboardOverlay?

    func refreshRadial() {
        guard !radialBusy else { return }
        radialBusy = true
        Task {
            defer { radialBusy = false }
            do {
                config = try await cli.getConfig()
                presets = try await cli.presets()
                devices = try await cli.microphones()
                lastErrorBanner = nil
            } catch { lastErrorBanner = error.localizedDescription }
        }
    }

    func editRadial(_ args: [String]) {
        guard !radialBusy else { return }
        radialBusy = true
        Task {
            defer { radialBusy = false }
            do {
                let updated = try await cli.editRadial(args)
                config = updated
                lastErrorBanner = nil
                appendLog(
                    level: "info",
                    message: "已更新 RT 轮盘（enabled=\(updated.rightTriggerHold.enabled)，cmd=\(args.joined(separator: " "))）并发送热重载。"
                )
                host.sendReload()
            } catch {
                lastErrorBanner = error.localizedDescription
                appendLog(level: "error", message: "更新 RT 轮盘失败：\(error.localizedDescription)")
            }
        }
    }

    func previewRadial() {
        guard let rt = config?.rightTriggerHold else { return }
        overlay.preview(
            items: rt.radialMenu.items,
            rotation: rt.radialMenu.rotationOffsetDegrees
        )
    }

    func toggleKeyboardOverlay() {
        host.sendKeyboardToggle()
    }

    func updateLeftLayerBinding(button: String, action: String) {
        guard !leftLayerBusy else { return }
        leftLayerBusy = true
        Task {
            defer { leftLayerBusy = false }
            do {
                config = try await cli.bindButton(button: button, action: action, layer: "leftTrigger")
                lastErrorBanner = nil
                lastActionNotice = "已更新 LT 组合键绑定并热重载。"
                host.sendReload()
            } catch {
                lastErrorBanner = error.localizedDescription
                appendLog(level: "error", message: error.localizedDescription)
            }
        }
    }

    func resetLeftLayerBindings() {
        guard !leftLayerBusy else { return }
        leftLayerBusy = true
        Task {
            defer { leftLayerBusy = false }
            do {
                var latest = try await cli.setConfig(key: "leftTriggerHold.enabled", value: "true")
                let defaultButtons = Set(LeftTriggerSlotSpec.defaultBindings.map { $0.button.lowercased() })
                for (btn, act) in latest.leftTriggerHold.bindings where act != "None" && !defaultButtons.contains(btn.lowercased()) {
                    latest = try await cli.bindButton(button: btn, action: "None", layer: "leftTrigger")
                }
                for item in LeftTriggerSlotSpec.defaultBindings {
                    latest = try await cli.bindButton(button: item.button, action: item.action, layer: "leftTrigger")
                }
                config = latest
                lastErrorBanner = nil
                lastActionNotice = "已恢复默认 LT 组合键（A=空格、B=删除、Y=Option+Tab 切窗口）并热重载。"
                host.sendReload()
            } catch {
                lastErrorBanner = error.localizedDescription
                appendLog(level: "error", message: error.localizedDescription)
            }
        }
    }

    func cycleMicrophone() {
        guard !radialBusy else { return }
        radialBusy = true
        Task {
            defer { radialBusy = false }
            do {
                let device = try await cli.cycleMicrophone()
                overlay.notify(true, device.name)
                devices = try await cli.microphones()
                lastErrorBanner = nil
            } catch { lastErrorBanner = error.localizedDescription }
        }
    }

    private let host = DaemonProcessHost()
    private let cli = DaemonCliClient()
    private var permissionTimer: Timer?
    private var isShuttingDown = false

    init() {
        if Self.hasExistingInstance() {
            isShuttingDown = true
            return
        }
        refreshPermissions()
        wireDaemonHost()
        startDaemonAndLoadInitialState()
        startPermissionPolling()
    }

    private static func hasExistingInstance() -> Bool {
        guard let bundleId = Bundle.main.bundleIdentifier, !bundleId.isEmpty else {
            return false
        }
        let myPid = ProcessInfo.processInfo.processIdentifier
        return NSRunningApplication.runningApplications(withBundleIdentifier: bundleId)
            .contains { $0.processIdentifier != myPid }
    }

    var menuBarIconName: String {
        if !permissions.allGranted {
            return "exclamationmark.triangle"
        }
        switch runtimeStatus?.state {
        case "Active":
            return "gamecontroller.fill"
        case "YieldedToSteam":
            return "pause.circle"
        case "Paused":
            return "pause.circle.fill"
        case "Error":
            return "exclamationmark.circle"
        default:
            return "gamecontroller"
        }
    }

    var isPaused: Bool {
        runtimeStatus?.state == "Paused"
    }

    func shutdown() {
        isShuttingDown = true
        permissionTimer?.invalidate()
        permissionTimer = nil
        overlay.dismiss()
        keyboardOverlay?.hide()
        keyboardVisible = false
        host.stop()
    }

    func togglePause() {
        if isPaused {
            host.sendResume()
            appendLog(level: "info", message: "已请求恢复 Padhelm 输入。")
        } else {
            host.sendPause()
            appendLog(level: "info", message: "已请求暂停 Padhelm 输入。")
        }
    }

    func reloadNow() {
        host.sendReload()
        Task { await loadConfigAndAutoStart() }
    }

    func setManualYield(_ active: Bool) {
        host.sendYield(active: active)
    }

    func updateConfigField(key: String, value: String) {
        Task {
            do {
                let updated = try await cli.setConfig(key: key, value: value)
                self.config = updated
                self.lastErrorBanner = nil
                self.host.sendReload()
            } catch {
                self.lastErrorBanner = error.localizedDescription
                self.appendLog(level: "error", message: error.localizedDescription)
            }
        }
    }

    func resetConfigToDefault() {
        Task {
            do {
                let updated = try await cli.resetConfig()
                self.config = updated
                self.lastErrorBanner = nil
                self.lastActionNotice = "已恢复默认配置并热重载。"
                self.host.sendReload()
            } catch {
                self.lastErrorBanner = error.localizedDescription
            }
        }
    }

    func syncSteamTemplate(mode: String, apply: Bool) {
        Task {
            do {
                let res = try await cli.syncSteam(mode: mode, apply: apply)
                self.lastErrorBanner = nil
                let target = res.targetPath ?? "（未知路径）"
                self.lastActionNotice = apply
                    ? "已写入并校验 Steam 模板（\(mode)）：\(target)"
                    : "dry-run 预览通过（\(mode)）：\(target)"
                self.appendLog(level: "info", message: self.lastActionNotice ?? "")
            } catch {
                self.lastErrorBanner = error.localizedDescription
                self.appendLog(level: "error", message: error.localizedDescription)
            }
        }
    }

    func setAutoStart(_ enabled: Bool) {
        Task {
            do {
                let res = try await cli.setAutoStart(enabled: enabled)
                self.autoStartEnabled = res.enabled ?? enabled
                self.lastErrorBanner = nil
                self.lastActionNotice = enabled ? "已启用登录自启（LaunchAgent）。" : "已关闭登录自启。"
            } catch {
                self.lastErrorBanner = error.localizedDescription
            }
        }
    }

    func refreshPermissions() {
        let ax = AXIsProcessTrusted()
        let hid = IOHIDCheckAccess(kIOHIDRequestTypeListenEvent) == kIOHIDAccessTypeGranted
        let next = MacPermissionSnapshot(accessibilityGranted: ax, inputMonitoringGranted: hid)
        if next != permissions {
            permissions = next
        }
    }

    func openAccessibilitySettings() {
        // 先调用带 prompt 选项的 AX API，确保系统把本 App 登记进「辅助功能」列表
        let options = [kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: true] as CFDictionary
        _ = AXIsProcessTrustedWithOptions(options)
        refreshPermissions()

        if let url = URL(
            string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility"
        ) {
            NSWorkspace.shared.open(url)
        }
    }

    func openInputMonitoringSettings() {
        // 先调用 IOHIDRequestAccess，确保系统把本 App 登记进「输入监控」列表并弹出授权提示
        _ = IOHIDRequestAccess(kIOHIDRequestTypeListenEvent)
        refreshPermissions()

        if let url = URL(
            string: "x-apple.systempreferences:com.apple.preference.security?Privacy_ListenEvent"
        ) {
            NSWorkspace.shared.open(url)
        }
    }

    private func wireDaemonHost() {
        host.onEvent = { [weak self] event in
            Task { @MainActor [weak self] in
                guard let self else { return }
                switch event {
                case .ready(let pid, let version):
                    self.daemonReadyVersion = version
                    self.lastErrorBanner = nil
                    self.host.sendKeyboardEnable()
                    self.appendLog(level: "info", message: "desk-daemon v\(version) 已就绪（PID \(pid)）。")
                    self.refreshRadial()
                case .status(let status):
                    self.runtimeStatus = status
                case .log(let level, let message):
                    self.appendLog(level: level, message: message)
                case .radial(let action, let session, let index, let items):
                    self.overlay.update(action, session, index, items,
                        self.config?.rightTriggerHold.radialMenu.rotationOffsetDegrees ?? 0)
                case .keyboard(let frame):
                    self.handleKeyboardFrame(frame)
                case .keyboardMode(let dualPad, let message):
                    self.config?.keyboardDualPad = dualPad
                    self.overlay.notify(true, message, title: "软键盘右板模式")
                    self.appendLog(level: "info", message: "软键盘右板模式已切换为：\(message)")
                case .microphone(let ok, let message):
                    self.overlay.notify(ok, message)
                    self.appendLog(level: ok ? "info" : "warn", message: message)
                    self.refreshRadial()
                case .unknown(let raw):
                    self.appendLog(level: "warn", message: "未识别事件：\(raw)")
                }
            }
        }

        host.onExit = { [weak self] code in
            Task { @MainActor [weak self] in
                guard let self, !self.isShuttingDown else { return }
                self.overlay.dismiss()
                self.keyboardOverlay?.hide()
                self.keyboardVisible = false
                self.appendLog(level: "warn", message: "desk-daemon 意外退出（退出码 \(code)），2 秒后自动拉起…")
                try? await Task.sleep(nanoseconds: 2_000_000_000)
                guard !self.isShuttingDown else { return }
                self.startDaemonOnly()
            }
        }
    }

    private func handleKeyboardFrame(_ frame: KeyboardFrameDTO) {
        if !frame.visible {
            keyboardOverlay?.hide()
            keyboardVisible = false
            return
        }
        if keyboardOverlay == nil {
            keyboardOverlay = KeyboardOverlay(callbacks: .init(
                onReady: { [weak self] st in
                    self?.host.sendKeyboardReady(session: st.session, revision: st.revision)
                },
                onDismiss: { [weak self] st in
                    self?.host.sendKeyboardDismiss(session: st.session, revision: st.revision)
                },
                onToggleDock: { [weak self] st in
                    self?.host.sendKeyboardToggleDock(session: st.session, revision: st.revision)
                },
                onKey: { [weak self] st, id, fg in
                    self?.host.sendKeyboardKey(session: st.session, revision: st.revision, keyId: id, foreground: fg)
                },
                onKeyDown: { [weak self] st, id, fg in
                    self?.host.sendKeyboardKeyDown(session: st.session, revision: st.revision, keyId: id, foreground: fg)
                },
                onCancelPress: { [weak self] st in
                    self?.host.sendKeyboardCancelPress(session: st.session, revision: st.revision)
                }
            ))
        }
        keyboardOverlay?.display(frame)
        keyboardVisible = true
    }

    private func startDaemonAndLoadInitialState() {
        startDaemonOnly()
        Task { await loadConfigAndAutoStart() }
    }

    private func startDaemonOnly() {
        do {
            try host.start()
        } catch {
            lastErrorBanner = error.localizedDescription
            appendLog(level: "error", message: error.localizedDescription)
        }
    }

    private func loadConfigAndAutoStart() async {
        do {
            self.config = try await cli.getConfig()
        } catch {
            self.lastErrorBanner = error.localizedDescription
        }
        if let auto = try? await cli.getAutoStartStatus() {
            self.autoStartEnabled = auto.enabled ?? false
        }
    }

    private func startPermissionPolling() {
        permissionTimer = Timer.scheduledTimer(withTimeInterval: 2.0, repeats: true) { [weak self] _ in
            Task { @MainActor [weak self] in
                self?.refreshPermissions()
            }
        }
    }

    private static let logFileURL: URL = {
        let dir = FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/Logs", isDirectory: true)
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        return dir.appendingPathComponent("Padhelm.log")
    }()

    private static let logDateFormatter: ISO8601DateFormatter = {
        let f = ISO8601DateFormatter()
        f.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        return f
    }()

    private func appendLog(level: String, message: String) {
        let now = Date()
        logs.append(LogEntry(timestamp: now, level: level, message: message))
        if logs.count > 50 {
            logs.removeFirst(logs.count - 50)
        }
        let line = "\(Self.logDateFormatter.string(from: now)) [\(level.uppercased())] \(message)\n"
        if let data = line.data(using: .utf8) {
            let url = Self.logFileURL
            if let attrs = try? FileManager.default.attributesOfItem(atPath: url.path),
               let size = attrs[.size] as? UInt64,
               size > 131_072
            {
                try? data.write(to: url, options: .atomic)
            } else if FileManager.default.fileExists(atPath: url.path),
                      let fh = try? FileHandle(forWritingTo: url)
            {
                defer { try? fh.close() }
                _ = try? fh.seekToEnd()
                try? fh.write(contentsOf: data)
            } else {
                try? data.write(to: url, options: .atomic)
            }
        }
    }
}
