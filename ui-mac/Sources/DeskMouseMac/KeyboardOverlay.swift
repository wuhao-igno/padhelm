import AppKit
import SwiftUI

/// 浮动键盘渲染与指针命中共用的精确几何布局（逻辑宽度 1000，高度 407）。
enum KeyboardGeometry {
    static let moveKeyId = 100
    static let closeKeyId = 102

    static func panelSize(for visibleFrame: NSRect) -> CGSize {
        let w = min(
            visibleFrame.width * 0.94,
            min(max(760, visibleFrame.width * 0.55), visibleFrame.height * 1.32)
        )
        let h = w * 0.407
        return CGSize(width: floor(w), height: floor(h))
    }

    static func panelOrigin(for visibleFrame: NSRect, size: CGSize, dockTop: Bool) -> NSPoint {
        let x = visibleFrame.minX + (visibleFrame.width - size.width) / 2
        let y = dockTop
            ? (visibleFrame.maxY - size.height - 10)
            : (visibleFrame.minY + 10)
        return NSPoint(x: floor(x), y: floor(y))
    }

    static func keyRect(_ cap: KeyboardCapDTO, width: CGFloat) -> CGRect {
        let unit = width / 1000.0
        return CGRect(
            x: (13.0 + CGFloat(cap.x) * 9.74 + 4.0) * unit,
            y: (58.0 + CGFloat(cap.row) * 67.0) * unit,
            width: (CGFloat(cap.width) * 9.74 - 8.0) * unit,
            height: 59.0 * unit
        )
    }

    static func headerRect(id: Int, width: CGFloat) -> CGRect {
        let unit = width / 1000.0
        switch id {
        case moveKeyId:
            return CGRect(x: 772.0 * unit, y: 9.0 * unit, width: 104.0 * unit, height: 36.0 * unit)
        case closeKeyId:
            return CGRect(x: 883.0 * unit, y: 9.0 * unit, width: 104.0 * unit, height: 36.0 * unit)
        default:
            return .zero
        }
    }

    static func hitTest(point: CGPoint, width: CGFloat, caps: [KeyboardCapDTO]) -> Int {
        if headerRect(id: moveKeyId, width: width).contains(point) { return moveKeyId }
        if headerRect(id: closeKeyId, width: width).contains(point) { return closeKeyId }
        for (idx, cap) in caps.enumerated() where keyRect(cap, width: width).contains(point) {
            return idx
        }
        return -1
    }
}

/// 浮动键盘薄界面共享状态（仅承载 Rust 下发的快照与本地指针悬停/按压视觉态）。
@MainActor
final class KeyboardOverlayState: ObservableObject {
    @Published var frame: KeyboardFrameDTO?
    @Published var caps: [KeyboardCapDTO] = []
    @Published var hoverId: Int = -1
    @Published var heldId: Int = -1
    @Published var panelWidth: CGFloat = 820
    @Published var panelHeight: CGFloat = 334
}

/// macOS SwiftUI 浮动键盘薄原生宿主：
/// - 面板永不抢占键盘焦点（`nonactivatingPanel` + `canBecomeKey = false`）；
/// - 不维护键位表和退格重复计时器，所有输入决策与连发由 Rust `desk-core` 统一控制；
/// - 监听前台应用切换与隐藏事件，失焦/移出/抬起立即通知 Rust 停止连发。
@MainActor
final class KeyboardOverlay {
    struct Callbacks {
        let onReady: (KeyboardFrameDTO) -> Void
        let onDismiss: (KeyboardFrameDTO) -> Void
        let onToggleDock: (KeyboardFrameDTO) -> Void
        let onKey: (KeyboardFrameDTO, Int, Int64) -> Void
        let onKeyDown: (KeyboardFrameDTO, Int, Int64) -> Void
        let onCancelPress: (KeyboardFrameDTO) -> Void
    }

    private let panel: NonActivatingOverlayPanel
    private let state = KeyboardOverlayState()
    private let callbacks: Callbacks
    private var currentWorkArea: NSRect = NSScreen.main?.visibleFrame ?? NSRect(x: 0, y: 0, width: 1440, height: 900)
    private var pressForeground: Int64 = 0
    private var repeatingBackspace = false
    private var workspaceObserver: NSObjectProtocol?

    init(callbacks: Callbacks) {
        self.callbacks = callbacks
        panel = NonActivatingOverlayPanel(
            contentRect: NSRect(x: 0, y: 0, width: 820, height: 334),
            styleMask: [.borderless, .nonactivatingPanel],
            backing: .buffered,
            defer: false
        )
        panel.hasShadow = true
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.level = .statusBar
        panel.ignoresMouseEvents = false
        panel.acceptsMouseMovedEvents = true
        panel.hidesOnDeactivate = false
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary]

        let rootView = KeyboardOverlayView(
            state: state,
            onPointerMove: { [weak self] pt in self?.handlePointerMove(pt) },
            onPointerExit: { [weak self] in self?.handlePointerExit() },
            onPointerDown: { [weak self] pt in self?.handlePointerDown(pt) },
            onPointerDrag: { [weak self] pt in self?.handlePointerDrag(pt) },
            onPointerUp: { [weak self] pt in self?.handlePointerUp(pt) }
        )
        panel.contentView = NSHostingView(rootView: rootView)

        workspaceObserver = NSWorkspace.shared.notificationCenter.addObserver(
            forName: NSWorkspace.didActivateApplicationNotification,
            object: nil,
            queue: .main
        ) { [weak self] _ in
            Task { @MainActor [weak self] in
                self?.handleFrontmostChanged()
            }
        }
    }

    deinit {
        if let observer = workspaceObserver {
            NSWorkspace.shared.notificationCenter.removeObserver(observer)
        }
    }

    var isVisible: Bool {
        panel.isVisible
    }

    func display(_ next: KeyboardFrameDTO) {
        if !next.visible {
            hide()
            return
        }

        let opening = !panel.isVisible || state.frame?.session != next.session
        let moved = state.frame?.dockBottom != next.dockBottom
        if opening || moved || state.frame?.revision != next.revision {
            if let keys = next.keys {
                state.caps = keys
            }
            cancelLocalPress(notifyRust: true)
        }
        if next.blocked && repeatingBackspace {
            cancelLocalPress(notifyRust: true)
        }

        state.frame = next

        if opening { locateScreenFromPointer() }
        if opening || moved {
            state.hoverId = -1
            applyPanelFrame(dockTop: next.dockBottom != true)
        }
        if opening {
            panel.orderFrontRegardless()
            callbacks.onReady(next)
        }
    }

    func hide() {
        cancelLocalPress(notifyRust: false)
        state.hoverId = -1
        state.frame = nil
        panel.orderOut(nil)
    }

    private func locateScreenFromPointer() {
        if let screen = NSScreen.screens.first(where: { $0.frame.contains(NSEvent.mouseLocation) }) ?? NSScreen.main {
            currentWorkArea = screen.visibleFrame
        }
    }

    private func applyPanelFrame(dockTop: Bool) {
        let size = KeyboardGeometry.panelSize(for: currentWorkArea)
        let origin = KeyboardGeometry.panelOrigin(for: currentWorkArea, size: size, dockTop: dockTop)
        state.panelWidth = size.width
        state.panelHeight = size.height
        panel.setFrame(NSRect(origin: origin, size: size), display: true)
    }

    private func currentFrontmostPid() -> Int64 {
        Int64(NSWorkspace.shared.frontmostApplication?.processIdentifier ?? 0)
    }

    private func cancelLocalPress(notifyRust: Bool) {
        let wasRepeating = repeatingBackspace
        repeatingBackspace = false
        state.heldId = -1
        pressForeground = 0
        if notifyRust, wasRepeating, let frame = state.frame {
            callbacks.onCancelPress(frame)
        }
    }

    private func handleFrontmostChanged() {
        guard panel.isVisible else { return }
        if repeatingBackspace || state.heldId >= 0 {
            cancelLocalPress(notifyRust: true)
        }
    }

    private func handlePointerMove(_ point: CGPoint) {
        let hit = KeyboardGeometry.hitTest(point: point, width: state.panelWidth, caps: state.caps)
        if state.hoverId != hit {
            state.hoverId = hit
        }
    }

    private func handlePointerExit() {
        if repeatingBackspace {
            cancelLocalPress(notifyRust: true)
        }
        if state.hoverId != -1 {
            state.hoverId = -1
        }
    }

    private func handlePointerDown(_ point: CGPoint) {
        guard let frame = state.frame else { return }
        let hit = KeyboardGeometry.hitTest(point: point, width: state.panelWidth, caps: state.caps)
        state.hoverId = hit
        state.heldId = hit
        pressForeground = currentFrontmostPid()
        repeatingBackspace = false

        if hit >= 0, hit < state.caps.count, state.caps[hit].label == "退格", !frame.blocked, pressForeground != 0 {
            repeatingBackspace = true
            callbacks.onKeyDown(frame, hit, pressForeground)
        }
    }

    private func handlePointerDrag(_ point: CGPoint) {
        let hit = KeyboardGeometry.hitTest(point: point, width: state.panelWidth, caps: state.caps)
        if state.hoverId != hit {
            state.hoverId = hit
        }
        if repeatingBackspace && hit != state.heldId {
            cancelLocalPress(notifyRust: true)
        }
    }

    private func handlePointerUp(_ point: CGPoint) {
        let hit = KeyboardGeometry.hitTest(point: point, width: state.panelWidth, caps: state.caps)
        let held = state.heldId
        let fg = pressForeground
        let wasRepeating = repeatingBackspace

        repeatingBackspace = false
        state.heldId = -1
        pressForeground = 0
        state.hoverId = hit

        guard let frame = state.frame else { return }

        if wasRepeating {
            callbacks.onCancelPress(frame)
            return
        }

        guard held >= 0, held == hit else { return }

        if held == KeyboardGeometry.moveKeyId {
            callbacks.onToggleDock(frame)
            return
        }
        if held == KeyboardGeometry.closeKeyId {
            callbacks.onDismiss(frame)
            return
        }
        guard !frame.blocked, fg != 0, fg == currentFrontmostPid(), held < state.caps.count else {
            return
        }
        callbacks.onKey(frame, held, fg)
    }
}

private struct KeyboardOverlayView: View {
    @ObservedObject var state: KeyboardOverlayState
    @Environment(\.colorScheme) private var colorScheme

    let onPointerMove: (CGPoint) -> Void
    let onPointerExit: () -> Void
    let onPointerDown: (CGPoint) -> Void
    let onPointerDrag: (CGPoint) -> Void
    let onPointerUp: (CGPoint) -> Void

    private var isLight: Bool { colorScheme == .light }
    private var scale: CGFloat { state.panelWidth / 1000.0 }

    private var bgColor: Color {
        isLight
            ? Color(red: 0.88, green: 0.91, blue: 0.945).opacity(0.92)
            : Color(red: 0.094, green: 0.125, blue: 0.173).opacity(0.92)
    }

    private var borderColor: Color {
        isLight ? Color.black.opacity(0.14) : Color.white.opacity(0.18)
    }

    private var inkColor: Color {
        isLight
            ? Color(red: 0.078, green: 0.137, blue: 0.212)
            : Color(red: 0.957, green: 0.973, blue: 1.0)
    }

    private var normalKeyColor: Color {
        isLight ? Color.white : Color(red: 0.212, green: 0.275, blue: 0.361)
    }

    private var specialKeyColor: Color {
        isLight
            ? Color(red: 0.788, green: 0.843, blue: 0.906)
            : Color(red: 0.161, green: 0.216, blue: 0.290)
    }

    private var selectedColor: Color {
        isLight
            ? Color(red: 0.031, green: 0.455, blue: 0.400)
            : Color(red: 0.490, green: 0.906, blue: 0.812)
    }

    private var pressedColor: Color {
        isLight
            ? Color(red: 0.020, green: 0.282, blue: 0.247)
            : Color(red: 0.792, green: 1.0, blue: 0.949)
    }

    private var rightSelectedColor: Color {
        isLight
            ? Color(red: 0.235, green: 0.318, blue: 0.776)
            : Color(red: 0.580, green: 0.675, blue: 1.0)
    }

    private var rightPressedColor: Color {
        isLight
            ? Color(red: 0.149, green: 0.208, blue: 0.561)
            : Color(red: 0.820, green: 0.875, blue: 1.0)
    }

    private var onAccentColor: Color {
        isLight ? .white : Color(red: 0.063, green: 0.180, blue: 0.188)
    }

    private var hoverOutlineColor: Color {
        isLight
            ? Color(red: 0.0, green: 0.357, blue: 0.800)
            : Color(red: 0.565, green: 0.776, blue: 1.0)
    }

    var body: some View {
        ZStack(alignment: .topLeading) {
            RoundedRectangle(cornerRadius: 22 * scale, style: .continuous)
                .fill(bgColor)
                .overlay(
                    RoundedRectangle(cornerRadius: 22 * scale, style: .continuous)
                        .stroke(borderColor, lineWidth: 1.2)
                )

            if let frame = state.frame {
                headerBar(frame: frame)
                ForEach(Array(state.caps.enumerated()), id: \.offset) { idx, cap in
                    let rect = KeyboardGeometry.keyRect(cap, width: state.panelWidth)
                    let special = cap.label.count > 1 || cap.row == 4
                    keyTile(
                        id: idx,
                        rect: rect,
                        label: cap.label,
                        fontSize: (special ? 20 : 28) * scale,
                        bold: !special,
                        special: special,
                        frame: frame
                    )
                }
            }

            KeyboardPointerCaptureBridge(
                onMove: onPointerMove,
                onExit: onPointerExit,
                onDown: onPointerDown,
                onDrag: onPointerDrag,
                onUp: onPointerUp
            )
        }
        .frame(width: state.panelWidth, height: state.panelHeight)
    }

    @ViewBuilder
    private func headerBar(frame: KeyboardFrameDTO) -> some View {
        if frame.blocked {
            Text("松开 LT 继续输入")
                .font(.system(size: 19 * scale, weight: .semibold))
                .foregroundColor(inkColor)
                .offset(x: 20 * scale, y: 14 * scale)
        } else if frame.dualPad {
            HStack(spacing: 14 * scale) {
                Text("双板打字模式 · 轻按输入")
                    .font(.system(size: 19 * scale, weight: .semibold))
                    .foregroundColor(selectedColor)
                Text("左板(L)左侧 · 右板(R)右侧 · RT 轮盘可切回鼠标")
                    .font(.system(size: 15 * scale))
                    .foregroundColor(inkColor.opacity(0.85))
            }
            .offset(x: 20 * scale, y: 15 * scale)
        } else {
            HStack(spacing: 14 * scale) {
                Text("左板选键 · 轻按输入")
                    .font(.system(size: 19 * scale, weight: .semibold))
                    .foregroundColor(selectedColor)
                Text("右板移鼠 · 轻按或 RB 点击 · 长按退格连删")
                    .font(.system(size: 15 * scale))
                    .foregroundColor(inkColor.opacity(0.85))
            }
            .offset(x: 20 * scale, y: 15 * scale)
        }

        let moveRect = KeyboardGeometry.headerRect(id: KeyboardGeometry.moveKeyId, width: state.panelWidth)
        let closeRect = KeyboardGeometry.headerRect(id: KeyboardGeometry.closeKeyId, width: state.panelWidth)

        keyTile(
            id: KeyboardGeometry.moveKeyId,
            rect: moveRect,
            label: frame.dockBottom == true ? "移到顶部" : "移到底部",
            fontSize: 15.5 * scale,
            bold: false,
            special: true,
            frame: frame
        )
        keyTile(
            id: KeyboardGeometry.closeKeyId,
            rect: closeRect,
            label: "收起",
            fontSize: 15.5 * scale,
            bold: false,
            special: true,
            frame: frame
        )
    }

    private func keyTile(
        id: Int,
        rect: CGRect,
        label: String,
        fontSize: CGFloat,
        bold: Bool,
        special: Bool,
        frame: KeyboardFrameDTO
    ) -> some View {
        let isLeftSelected = frame.selected == id
        let isRightSelected = frame.rightSelected == id
        let isLeftDown = isLeftSelected && frame.pressed
        let isRightDown = isRightSelected && frame.rightPressed
        let isDown = state.heldId == id || isLeftDown || isRightDown
        let isActive = (label == "Shift" && frame.shift) || (label == "ABC" && frame.symbols)
        let isHovered = state.hoverId == id
        let fill: Color = {
            if isRightDown && !isLeftDown && state.heldId != id {
                return rightPressedColor
            }
            if isDown {
                return pressedColor
            }
            if isLeftSelected || isActive {
                return selectedColor
            }
            if isRightSelected {
                return rightSelectedColor
            }
            return special ? specialKeyColor : normalKeyColor
        }()
        let fg: Color = (isLeftSelected || isRightSelected || isDown || isActive) ? onAccentColor : inkColor

        return ZStack(alignment: .topLeading) {
            RoundedRectangle(cornerRadius: 9 * scale, style: .continuous)
                .fill(fill)
                .overlay(
                    RoundedRectangle(cornerRadius: 9 * scale, style: .continuous)
                        .stroke(hoverOutlineColor, lineWidth: isHovered ? 2.6 * scale : 0)
                )
            Text(label)
                .font(.system(size: fontSize, weight: bold ? .bold : .medium))
                .foregroundColor(fg)
                .lineLimit(1)
                .minimumScaleFactor(0.7)
                .frame(width: rect.width, height: rect.height)
            if isLeftSelected {
                Text("L")
                    .font(.system(size: 13 * scale, weight: .bold))
                    .foregroundColor(onAccentColor)
                    .padding(.leading, 4 * scale)
                    .padding(.top, 2 * scale)
            }
            if isRightSelected {
                Text("R")
                    .font(.system(size: 13 * scale, weight: .bold))
                    .foregroundColor(onAccentColor)
                    .frame(width: rect.width - 4 * scale, alignment: .trailing)
                    .padding(.top, 2 * scale)
            }
        }
        .frame(width: rect.width, height: rect.height)
        .offset(x: rect.minX, y: rect.minY)
    }
}

/// 顶层透明 AppKit 捕获视图：保证首击即响应、精确悬停与按压追踪，且绝不触发窗口激活。
private struct KeyboardPointerCaptureBridge: NSViewRepresentable {
    let onMove: (CGPoint) -> Void
    let onExit: () -> Void
    let onDown: (CGPoint) -> Void
    let onDrag: (CGPoint) -> Void
    let onUp: (CGPoint) -> Void

    func makeNSView(context: Context) -> KeyboardHitCaptureNSView {
        let view = KeyboardHitCaptureNSView()
        updateCallbacks(view)
        return view
    }

    func updateNSView(_ nsView: KeyboardHitCaptureNSView, context: Context) {
        updateCallbacks(nsView)
    }

    private func updateCallbacks(_ view: KeyboardHitCaptureNSView) {
        view.onMove = onMove
        view.onExit = onExit
        view.onDown = onDown
        view.onDrag = onDrag
        view.onUp = onUp
    }
}

private final class KeyboardHitCaptureNSView: NSView {
    var onMove: ((CGPoint) -> Void)?
    var onExit: (() -> Void)?
    var onDown: ((CGPoint) -> Void)?
    var onDrag: ((CGPoint) -> Void)?
    var onUp: ((CGPoint) -> Void)?

    private var trackingArea: NSTrackingArea?

    override var isFlipped: Bool { true }
    override var acceptsFirstResponder: Bool { false }
    override var mouseDownCanMoveWindow: Bool { false }

    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }

    override func updateTrackingAreas() {
        super.updateTrackingAreas()
        if let existing = trackingArea {
            removeTrackingArea(existing)
        }
        let area = NSTrackingArea(
            rect: bounds,
            options: [.mouseMoved, .mouseEnteredAndExited, .activeAlways, .inVisibleRect],
            owner: self,
            userInfo: nil
        )
        addTrackingArea(area)
        trackingArea = area
    }

    override func mouseMoved(with event: NSEvent) {
        onMove?(convert(event.locationInWindow, from: nil))
    }

    override func mouseExited(with event: NSEvent) {
        onExit?()
    }

    override func mouseDown(with event: NSEvent) {
        onDown?(convert(event.locationInWindow, from: nil))
    }

    override func mouseDragged(with event: NSEvent) {
        onDrag?(convert(event.locationInWindow, from: nil))
    }

    override func mouseUp(with event: NSEvent) {
        onUp?(convert(event.locationInWindow, from: nil))
    }
}
