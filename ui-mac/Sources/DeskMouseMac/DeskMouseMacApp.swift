import AppKit
import SwiftUI

/// 应用生命周期代理：
/// - 启动时执行单实例保护，避免重复拉起多个 `desk-daemon` 抢占手柄；
/// - 退出前优雅停止 `desk-daemon` 释放全部按键。
final class AppLifecycleDelegate: NSObject, NSApplicationDelegate {
    weak var viewModel: AppViewModel?

    func applicationDidFinishLaunching(_ notification: Notification) {
        guard let bundleId = Bundle.main.bundleIdentifier else { return }
        let currentPid = ProcessInfo.processInfo.processIdentifier
        let others = NSRunningApplication.runningApplications(withBundleIdentifier: bundleId)
            .filter { $0.processIdentifier != currentPid }
        if let existing = others.first {
            existing.activate(options: [])
            NSApp.terminate(nil)
        }
    }

    func applicationWillTerminate(_ notification: Notification) {
        viewModel?.shutdown()
    }
}

/// Padhelm macOS 原生菜单栏入口（零 FFI 薄壳）。
@main
struct DeskMouseMacApp: App {
    @NSApplicationDelegateAdaptor(AppLifecycleDelegate.self) private var appDelegate
    @StateObject private var vm = AppViewModel()
    @Environment(\.openWindow) private var openWindow

    var body: some Scene {
        MenuBarExtra("Padhelm", systemImage: vm.menuBarIconName) {
            menuContent
                .onAppear {
                    appDelegate.viewModel = vm
                    vm.refreshPermissions()
                }
        }

        Window("Padhelm 设置", id: "settings") {
            SettingsView(vm: vm)
        }
        .defaultSize(width: 600, height: 680)
    }

    @ViewBuilder
    private var menuContent: some View {
        let stateText = vm.runtimeStatus?.localizedState ?? "初始化中…"
        let ctrlText = vm.runtimeStatus?.controllerName ?? ""
        Text("状态：\(stateText)\(ctrlText.isEmpty ? "" : "（\(ctrlText)）")")

        if !vm.permissions.allGranted {
            Divider()
            if !vm.permissions.accessibilityGranted {
                Button("⚠️ 授权辅助功能（Accessibility）…") {
                    vm.openAccessibilitySettings()
                }
            }
            if !vm.permissions.inputMonitoringGranted {
                Button("⚠️ 授权输入监控（Input Monitoring）…") {
                    vm.openInputMonitoringSettings()
                }
            }
        }

        Divider()

        Button(vm.isPaused ? "恢复 Padhelm" : "暂停 Padhelm") {
            vm.togglePause()
        }

        Button(vm.keyboardVisible ? "收起浮动键盘（View）" : "打开浮动键盘（View）") {
            vm.toggleKeyboardOverlay()
        }
        .disabled(vm.runtimeStatus?.state != "Active" && !vm.keyboardVisible)

        Button("预览 RT 快捷轮盘") {
            vm.previewRadial()
        }
        .disabled(vm.config == nil)

        if let cfg = vm.config {
            Toggle(
                "左触控板自然滚动（反转垂直）",
                isOn: Binding(
                    get: { cfg.invertVerticalScroll },
                    set: { vm.updateConfigField(key: "invertVerticalScroll", value: $0 ? "true" : "false") }
                )
            )

            Toggle(
                "触控板震动反馈",
                isOn: Binding(
                    get: { cfg.trackpadHapticsEnabled },
                    set: { vm.updateConfigField(key: "trackpadHapticsEnabled", value: $0 ? "true" : "false") }
                )
            )
        }

        Button("立即重载配置") {
            vm.reloadNow()
        }

        Divider()

        Button("打开设置与日志…") {
            NSApp.activate(ignoringOtherApps: true)
            openWindow(id: "settings")
        }

        Divider()

        Button("退出 Padhelm") {
            vm.shutdown()
            NSApplication.shared.terminate(nil)
        }
        .keyboardShortcut("q")
    }
}
