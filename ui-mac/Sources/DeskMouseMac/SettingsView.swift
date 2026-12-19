import SwiftUI

/// 设置与诊断窗口：权限引导、运行态卡片、灵敏度/滚轮/触觉、LT 组合层、Steam 共存同步与实时日志。
struct SettingsView: View {
    @ObservedObject var vm: AppViewModel

    @State private var mouseSensText = ""
    @State private var scrollSensText = ""

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 14) {
                permissionsCard
                statusCard
                if let err = vm.lastErrorBanner, !err.isEmpty {
                    bannerBox(text: err, tint: .red)
                }
                if let notice = vm.lastActionNotice, !notice.isEmpty {
                    bannerBox(text: notice, tint: .green)
                }
                tuningCard
                radialCard
                steamCard
                logsCard
            }
            .padding(16)
        }
        .frame(minWidth: 560, minHeight: 620)
        .onAppear {
            syncTextFieldsFromConfig()
            vm.refreshPermissions()
            vm.refreshRadial()
        }
        .onChange(of: vm.config) { _ in
            syncTextFieldsFromConfig()
        }
    }

    @ViewBuilder private var radialCard: some View {
        if let rt = vm.config?.rightTriggerHold {
            let ids = rt.radialMenu.microphoneIds
            let choices = ids + vm.devices.map(\.id).filter { !ids.contains($0) }
            GroupBox("RT 快捷轮盘") {
                VStack(alignment: .leading, spacing: 10) {
                    Toggle("按住右扳机打开，右摇杆选择，松开执行，回中取消", isOn: Binding(
                        get: { rt.enabled }, set: { vm.editRadial(["radial", $0 ? "on" : "off"]) }))
                    LazyVGrid(columns: [GridItem(.flexible()), GridItem(.flexible())]) {
                        ForEach(0..<8, id: \.self) { i in
                            let directions = ["上", "右上", "右", "右下", "下", "左下", "左", "左上"]
                            let item = i < rt.radialMenu.items.count ? rt.radialMenu.items[i] : nil
                            Menu {
                                ForEach(vm.presets, id: \.id) { preset in
                                    Button(preset.label) { vm.editRadial(["radial", "set", String(i), preset.id]) }
                                }
                            } label: {
                                Text(directions[i] + " · " + ((item?.label.isEmpty ?? true) ? "留空" : (item?.label ?? "")))
                            }
                        }
                    }
                    Divider()
                    HStack {
                        Text("按勾选顺序轮换输入，跳过离线设备").font(.caption)
                        Spacer()
                        Button("刷新设备") { vm.refreshRadial() }
                        Button("切换到下一个") { vm.cycleMicrophone() }
                            .disabled(!vm.devices.contains { ids.contains($0.id) && !$0.isDefault })
                    }
                    ForEach(choices, id: \.self) { id in
                        let device = vm.devices.first { $0.id == id }
                        let name = device?.name ?? "离线设备  \(id)"
                        Toggle(name + (device?.isDefault == true ? " · 当前默认" : ""), isOn: Binding(
                            get: { ids.contains(id) },
                            set: { on in
                                let next = on ? ids + [id] : ids.filter { $0 != id }
                                vm.editRadial(["mic", "select"] + next)
                            }
                        )).help(id)
                    }
                }
                .disabled(vm.radialBusy)
            }
        }
    }

    // MARK: - 权限引导卡片

    private var permissionsCard: some View {
        GroupBox("macOS 隐私权限（使用固定本地证书签名以防重编译掉权限）") {
            VStack(alignment: .leading, spacing: 8) {
                permissionRow(
                    title: "辅助功能（Accessibility）",
                    detail: "CoreGraphics 鼠键与平滑 2D 滚轮注入",
                    granted: vm.permissions.accessibilityGranted,
                    action: vm.openAccessibilitySettings
                )
                permissionRow(
                    title: "输入监控（Input Monitoring）",
                    detail: "IOKit HID 读取 2026 Steam Controller (Triton)",
                    granted: vm.permissions.inputMonitoringGranted,
                    action: vm.openInputMonitoringSettings
                )
            }
            .padding(.top, 4)
        }
    }

    private func permissionRow(
        title: String,
        detail: String,
        granted: Bool,
        action: @escaping () -> Void
    ) -> some View {
        HStack {
            Image(systemName: granted ? "checkmark.circle.fill" : "exclamationmark.triangle.fill")
                .foregroundColor(granted ? .green : .orange)
            VStack(alignment: .leading, spacing: 2) {
                Text(title).font(.headline)
                Text(detail).font(.caption).foregroundColor(.secondary)
            }
            Spacer()
            if granted {
                Text("已授权").foregroundColor(.green).font(.caption)
            } else {
                Button("前往设置", action: action)
            }
        }
    }

    // MARK: - 运行态卡片

    private var statusCard: some View {
        GroupBox("引擎运行状态") {
            VStack(alignment: .leading, spacing: 6) {
                if let st = vm.runtimeStatus {
                    infoLine("状态", st.localizedState)
                    infoLine("手柄", st.controllerName.isEmpty ? "（未连接）" : st.controllerName)
                    infoLine("Steam 状态", st.localizedSteamState)
                    infoLine("输入后端", "\(st.inputBackendName)（\(st.inputBackend)）")
                    infoLine("有效绑定数", "\(st.bindingsCount)")
                    if let msg = st.lastMessage, !msg.isEmpty {
                        infoLine("提示", msg)
                    }
                } else {
                    Text("正在等待 desk-daemon 状态上报…").foregroundColor(.secondary)
                }

                HStack(spacing: 10) {
                    Button(vm.isPaused ? "恢复接管" : "暂停接管") {
                        vm.togglePause()
                    }
                    Button("立即重载配置") {
                        vm.reloadNow()
                    }
                    Spacer()
                    Toggle("登录自启 (LaunchAgent)", isOn: Binding(
                        get: { vm.autoStartEnabled },
                        set: { vm.setAutoStart($0) }
                    ))
                    .toggleStyle(.checkbox)
                }
                .padding(.top, 4)
            }
            .padding(.top, 4)
        }
    }

    // MARK: - 灵敏度 / 滚轮 / 触觉 / LT 层

    private var tuningCard: some View {
        GroupBox("触控板、触觉与 LT 组合键") {
            if let cfg = vm.config {
                VStack(alignment: .leading, spacing: 10) {
                    HStack {
                        Text("右板鼠标灵敏度").frame(width: 140, alignment: .leading)
                        TextField("1200", text: $mouseSensText)
                            .textFieldStyle(.roundedBorder)
                            .frame(width: 100)
                        Button("应用") {
                            vm.updateConfigField(key: "mouseSensitivity", value: mouseSensText)
                        }
                        Spacer()
                        Text("左板滚轮灵敏度")
                        TextField("32", text: $scrollSensText)
                            .textFieldStyle(.roundedBorder)
                            .frame(width: 80)
                        Button("应用") {
                            vm.updateConfigField(key: "scrollSensitivity", value: scrollSensText)
                        }
                    }

                    Toggle("反转垂直滚轮（自然滚动）", isOn: Binding(
                        get: { cfg.invertVerticalScroll },
                        set: { vm.updateConfigField(key: "invertVerticalScroll", value: $0 ? "true" : "false") }
                    ))

                    Toggle("反转水平滚轮方向", isOn: Binding(
                        get: { cfg.invertHorizontalScroll },
                        set: { vm.updateConfigField(key: "invertHorizontalScroll", value: $0 ? "true" : "false") }
                    ))

                    HStack {
                        Toggle("启用触控板 LRA 触觉反馈", isOn: Binding(
                            get: { cfg.trackpadHapticsEnabled },
                            set: { vm.updateConfigField(key: "trackpadHapticsEnabled", value: $0 ? "true" : "false") }
                        ))
                        Spacer()
                        Picker("强度", selection: Binding(
                            get: { cfg.trackpadHapticsStrength },
                            set: { vm.updateConfigField(key: "trackpadHapticsStrength", value: $0) }
                        )) {
                            Text("轻柔 (Low)").tag("Low")
                            Text("适中 (Medium)").tag("Medium")
                            Text("明显 (High)").tag("High")
                        }
                        .frame(width: 180)
                    }

                    Toggle("启用左扳机组合键层（LT+B=Backspace、LT+A=Space、LT+Y=Option+Tab 切窗口）", isOn: Binding(
                        get: { cfg.leftTriggerHold.enabled },
                        set: { vm.updateConfigField(key: "leftTriggerHold.enabled", value: $0 ? "true" : "false") }
                    ))

                    HStack {
                        Spacer()
                        Button("恢复默认配置") {
                            vm.resetConfigToDefault()
                        }
                    }
                }
                .padding(.top, 4)
            } else {
                Text("正在读取 config.json…").foregroundColor(.secondary)
            }
        }
    }

    // MARK: - Steam 共存与模板同步

    private var steamCard: some View {
        GroupBox("Steam 共存策略与桌面模板") {
            if let cfg = vm.config {
                VStack(alignment: .leading, spacing: 10) {
                    Picker("共存模式", selection: Binding(
                        get: { cfg.steamCoexistenceMode },
                        set: { vm.updateConfigField(key: "steamCoexistenceMode", value: $0) }
                    )) {
                        Text("开 Steam 即礼让（OffWhileSteam）").tag("OffWhileSteam")
                        Text("仅游戏时礼让（OffOnlyInGame，推荐配 Blank）").tag("OffOnlyInGame")
                        Text("手动控制（Manual）").tag("Manual")
                    }

                    HStack(spacing: 10) {
                        Button("同步 Mapped 模板") {
                            vm.syncSteamTemplate(mode: "mapped", apply: true)
                        }
                        Button("同步 Blank 清零模板") {
                            vm.syncSteamTemplate(mode: "blank", apply: true)
                        }
                        Button("仅预览 (dry-run)") {
                            vm.syncSteamTemplate(mode: "blank", apply: false)
                        }
                    }
                }
                .padding(.top, 4)
            }
        }
    }

    // MARK: - 实时日志

    private var logsCard: some View {
        GroupBox("最近运行日志（内存保留最近 50 条）") {
            VStack(alignment: .leading, spacing: 4) {
                if vm.logs.isEmpty {
                    Text("暂无日志").foregroundColor(.secondary).font(.caption)
                } else {
                    ForEach(vm.logs.reversed().prefix(15)) { entry in
                        HStack(alignment: .top, spacing: 6) {
                            Text(entry.level.uppercased())
                                .font(.caption2.monospaced())
                                .foregroundColor(entry.level == "error" ? .red : (entry.level == "warn" ? .orange : .secondary))
                                .frame(width: 42, alignment: .leading)
                            Text(entry.message)
                                .font(.caption.monospaced())
                                .textSelection(.enabled)
                        }
                    }
                }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(.top, 4)
        }
    }

    private func infoLine(_ label: String, _ value: String) -> some View {
        HStack {
            Text(label)
                .foregroundColor(.secondary)
                .frame(width: 90, alignment: .leading)
            Text(value).textSelection(.enabled)
        }
    }

    private func bannerBox(text: String, tint: Color) -> some View {
        Text(text)
            .font(.caption)
            .padding(8)
            .frame(maxWidth: .infinity, alignment: .leading)
            .background(tint.opacity(0.12))
            .cornerRadius(6)
    }

    private func syncTextFieldsFromConfig() {
        guard let cfg = vm.config else { return }
        mouseSensText = String(format: "%.0f", cfg.mouseSensitivity)
        scrollSensText = String(format: "%.0f", cfg.scrollSensitivity)
    }
}
