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
                leftTriggerCard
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

    // MARK: - RT 快捷轮盘（3×3 方位九宫格 + 预览 + 麦克风轮换）

    @ViewBuilder private var radialCard: some View {
        if let rt = vm.config?.rightTriggerHold {
            let ids = rt.radialMenu.microphoneIds
            let choices = ids + vm.devices.map(\.id).filter { !ids.contains($0) }
            let onlineCount = vm.devices.filter { ids.contains($0.id) }.count
            // 3×3 九宫格映射到 8 扇区编号（nil 为正中「预览轮盘」按钮）：
            // 左上(7) 上(0) 右上(1) / 左(6) 预览 右(2) / 左下(5) 下(4) 右下(3)
            let gridSlots: [Int?] = [7, 0, 1, 6, nil, 2, 5, 4, 3]
            let directions = ["↑ 上", "↗ 右上", "→ 右", "↘ 右下", "↓ 下", "↙ 左下", "← 左", "↖ 左上"]

            GroupBox("RT 快捷轮盘") {
                VStack(alignment: .leading, spacing: 10) {
                    HStack {
                        VStack(alignment: .leading, spacing: 2) {
                            Text("按住右扳机（RT）打开轮盘，右摇杆选方向，松开执行，回中取消")
                                .font(.subheadline)
                            Text(rt.enabled ? "当前已启用：按住右扳机 ≥ 65% 即可唤出轮盘。" : "当前已关闭：请先打开右侧开关，否则按住 RT 不会唤出轮盘。")
                                .font(.caption)
                                .foregroundColor(rt.enabled ? .green : .orange)
                        }
                        Spacer()
                        Toggle(rt.enabled ? "已启用" : "已关闭", isOn: Binding(
                            get: { rt.enabled }, set: { vm.editRadial(["radial", $0 ? "on" : "off"]) }))
                            .toggleStyle(.switch)
                    }

                    LazyVGrid(
                        columns: [GridItem(.flexible()), GridItem(.flexible()), GridItem(.flexible())],
                        spacing: 8
                    ) {
                        ForEach(0..<9, id: \.self) { cell in
                            if let sector = gridSlots[cell] {
                                let item = sector < rt.radialMenu.items.count ? rt.radialMenu.items[sector] : nil
                                let currentText: String = {
                                    guard let item, item.action != "None" else { return "留空" }
                                    return item.label.isEmpty ? item.action : item.label
                                }()
                                VStack(alignment: .leading, spacing: 3) {
                                    Text(directions[sector])
                                        .font(.caption)
                                        .foregroundColor(.secondary)
                                    Menu {
                                        ForEach(vm.presets, id: \.id) { preset in
                                            Button(preset.label) {
                                                vm.editRadial(["radial", "set", String(sector), preset.id])
                                            }
                                        }
                                    } label: {
                                        Text(currentText)
                                            .lineLimit(1)
                                            .frame(maxWidth: .infinity, alignment: .leading)
                                    }
                                    .menuStyle(.borderedButton)
                                }
                            } else {
                                VStack {
                                    Spacer(minLength: 10)
                                    Button("预览轮盘") {
                                        vm.previewRadial()
                                    }
                                    .buttonStyle(.borderedProminent)
                                    Spacer(minLength: 0)
                                }
                            }
                        }
                    }

                    Divider()

                    HStack {
                        VStack(alignment: .leading, spacing: 2) {
                            Text("麦克风轮换").font(.subheadline.weight(.semibold))
                            Text(
                                ids.count < 2
                                    ? "勾选两个或更多麦克风，即可来回切换（跳过离线设备）。"
                                    : "已选择 \(ids.count) 个输入设备，\(onlineCount) 个在线。"
                            )
                            .font(.caption)
                            .foregroundColor(.secondary)
                        }
                        Spacer()
                        Button("刷新设备") { vm.refreshRadial() }
                        Button("切换到下一个") { vm.cycleMicrophone() }
                            .disabled(!vm.devices.contains { ids.contains($0.id) && !$0.isDefault })
                    }

                    ForEach(choices, id: \.self) { id in
                        let device = vm.devices.first { $0.id == id }
                        let rank = ids.firstIndex(of: id)
                        let prefix = rank.map { "\($0 + 1) · " } ?? ""
                        let name = device?.name ?? "离线设备  \(id)"
                        Toggle(
                            prefix + name + (device?.isDefault == true ? " · 当前默认" : ""),
                            isOn: Binding(
                                get: { ids.contains(id) },
                                set: { on in
                                    let next = on ? ids + [id] : ids.filter { $0 != id }
                                    vm.editRadial(["mic", "select"] + next)
                                }
                            )
                        )
                        .help(id)
                    }
                }
                .padding(.top, 4)
                .disabled(vm.radialBusy)
            }
        }
    }

    // MARK: - LT 组合键配置面板（按住左扳机）

    @ViewBuilder private var leftTriggerCard: some View {
        if let lt = vm.config?.leftTriggerHold {
            GroupBox("LT 组合键（按住左扳机）") {
                VStack(alignment: .leading, spacing: 10) {
                    HStack {
                        Toggle("启用左扳机（LT）组合键层", isOn: Binding(
                            get: { lt.enabled },
                            set: { vm.updateConfigField(key: "leftTriggerHold.enabled", value: $0 ? "true" : "false") }
                        ))
                        Spacer()
                        Text("LT 层有效绑定 \(lt.effectiveBindingCount) 个")
                            .font(.caption)
                            .foregroundColor(.secondary)
                        Button("恢复默认 LT 组合键") {
                            vm.resetLeftLayerBindings()
                        }
                    }

                    Text("按住左扳机 ≥ 0.65 进入 LT 组合层（低于 0.45 退出）；未绑定槽位自动回落基础键位。默认：LT+B=删除、LT+A=空格、LT+Y=Option+Tab 切窗口。")
                        .font(.caption)
                        .foregroundColor(.secondary)

                    LazyVGrid(columns: [GridItem(.flexible()), GridItem(.flexible())], spacing: 8) {
                        ForEach(LeftTriggerSlotSpec.all) { slot in
                            let currentAction = lt.bindings[slot.canonicalButton] ?? "None"
                            let currentLabel = MacActionOption.displayLabel(for: currentAction)
                            HStack(spacing: 8) {
                                Text(slot.title)
                                    .font(.caption)
                                    .frame(width: 112, alignment: .leading)
                                Menu {
                                    if currentAction != "None",
                                       !MacActionOption.presets.contains(where: { $0.action == currentAction })
                                    {
                                        Button("当前自定义：\(currentAction)") {}
                                            .disabled(true)
                                        Divider()
                                    }
                                    ForEach(MacActionOption.presets) { option in
                                        Button {
                                            vm.updateLeftLayerBinding(
                                                button: slot.canonicalButton,
                                                action: option.action
                                            )
                                        } label: {
                                            if option.action == currentAction {
                                                Label(option.label, systemImage: "checkmark")
                                            } else {
                                                Text(option.label)
                                            }
                                        }
                                    }
                                } label: {
                                    Text(currentLabel)
                                        .lineLimit(1)
                                        .frame(maxWidth: .infinity, alignment: .leading)
                                }
                                .menuStyle(.borderedButton)
                            }
                        }
                    }

                    Text("改动 LT 组合键开关或槽位后立即保存到 config.json 并热重载引擎。")
                        .font(.caption)
                        .foregroundColor(.secondary)
                }
                .padding(.top, 4)
                .disabled(vm.leftLayerBusy)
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
                    Button(vm.keyboardVisible ? "收起浮动键盘" : "打开浮动键盘") {
                        vm.toggleKeyboardOverlay()
                    }
                    .disabled(vm.runtimeStatus?.state != "Active" && !vm.keyboardVisible)
                    .help("手柄已连接时也可按 View 键切换浮动软键盘")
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

    // MARK: - 灵敏度 / 滚轮 / 触觉

    private var tuningCard: some View {
        GroupBox("触控板与触觉反馈") {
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

                    Toggle("浮动键盘启用双触控板打字（右板同左板打字，关闭则保持鼠标）", isOn: Binding(
                        get: { cfg.keyboardDualPad },
                        set: { vm.updateConfigField(key: "keyboardDualPad", value: $0 ? "true" : "false") }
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
