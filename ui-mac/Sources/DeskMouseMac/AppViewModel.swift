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
    private let overlay = RadialOverlay()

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
                config = try await cli.editRadial(args)
                lastErrorBanner = nil
                host.sendReload()
            } catch { lastErrorBanner = error.localizedDescription }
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
        refreshPermissions()
        wireDaemonHost()
        startDaemonAndLoadInitialState()
        startPermissionPolling()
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
                    self.appendLog(level: "info", message: "desk-daemon v\(version) 已就绪（PID \(pid)）。")
                case .status(let status):
                    self.runtimeStatus = status
                case .log(let level, let message):
                    self.appendLog(level: level, message: message)
                case .radial(let action, let session, let index, let items):
                    self.overlay.update(action, session, index, items,
                        self.config?.rightTriggerHold.radialMenu.rotationOffsetDegrees ?? 0)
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
                self.appendLog(level: "warn", message: "desk-daemon 意外退出（退出码 \(code)），2 秒后自动拉起…")
                try? await Task.sleep(nanoseconds: 2_000_000_000)
                guard !self.isShuttingDown else { return }
                self.startDaemonOnly()
            }
        }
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

    private func appendLog(level: String, message: String) {
        logs.append(LogEntry(timestamp: Date(), level: level, message: message))
        if logs.count > 50 {
            logs.removeFirst(logs.count - 50)
        }
    }
}
