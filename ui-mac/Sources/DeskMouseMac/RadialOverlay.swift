import AppKit
import SwiftUI

/// 不抢占系统焦点的无边框悬浮面板，确保前台应用继续接收轮盘与快捷键输入。
final class NonActivatingOverlayPanel: NSPanel {
    override var canBecomeKey: Bool { false }
    override var canBecomeMain: Bool { false }
}

@MainActor
private final class RadialOverlayState: ObservableObject {
    enum Content {
        case hidden
        case wheel(items: [RadialItem], index: Int, rotation: Double, preview: Bool)
        case notification(title: String, ok: Bool, message: String)
    }

    @Published var content: Content = .hidden
}

/// 非激活透明浮层：渲染 RT 8 扇区轮盘、预览态及麦克风切换提示。
@MainActor
final class RadialOverlay {
    private let panel: NonActivatingOverlayPanel
    private let state = RadialOverlayState()
    private var session: UInt64?
    private var timeout: Task<Void, Never>?

    init() {
        panel = NonActivatingOverlayPanel(
            contentRect: NSRect(x: 0, y: 0, width: 460, height: 460),
            styleMask: [.borderless, .nonactivatingPanel],
            backing: .buffered,
            defer: false
        )
        panel.hasShadow = false
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.level = .statusBar
        panel.ignoresMouseEvents = true
        panel.hidesOnDeactivate = false
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary]
        panel.contentView = NSHostingView(rootView: RadialOverlayRootView(state: state))
    }

    func dismiss() {
        timeout?.cancel()
        timeout = nil
        session = nil
        state.content = .hidden
        panel.orderOut(nil)
    }

    func update(_ action: String, _ id: UInt64, _ index: Int, _ items: [RadialItem], _ rotation: Double) {
        if action == "open" {
            timeout?.cancel()
            timeout = nil
            session = id
            locateToPointerScreen()
        }
        guard session == id else { return }
        guard action == "open" || action == "update" else {
            dismiss()
            return
        }
        state.content = .wheel(items: items, index: index, rotation: rotation, preview: false)
        panel.orderFrontRegardless()
    }

    /// 在设置页中预览当前轮盘布局（2.5 秒后自动收起；若正处于真实 RT 会话中则忽略）。
    func preview(items: [RadialItem], rotation: Double) {
        guard session == nil else { return }
        timeout?.cancel()
        locateToPointerScreen()
        let firstBound = items.firstIndex(where: { $0.action != "None" }) ?? -1
        state.content = .wheel(items: items, index: firstBound, rotation: rotation, preview: true)
        panel.orderFrontRegardless()
        timeout = Task { [weak self] in
            try? await Task.sleep(nanoseconds: 2_500_000_000)
            if !Task.isCancelled {
                self?.dismiss()
            }
        }
    }

    func notify(_ ok: Bool, _ message: String, title: String? = nil) {
        guard session == nil else { return }
        timeout?.cancel()
        locateToPointerScreen()
        let heading = title ?? (ok ? "当前麦克风" : "未切换")
        state.content = .notification(title: heading, ok: ok, message: message)
        panel.orderFrontRegardless()
        timeout = Task { [weak self] in
            try? await Task.sleep(nanoseconds: 1_700_000_000)
            if !Task.isCancelled {
                self?.dismiss()
            }
        }
    }

    /// 定位到当前指针所在的显示屏中央（同一次按住会话期间固定，避免切换方向时跳动）。
    private func locateToPointerScreen() {
        if let screen = NSScreen.screens.first(where: { $0.frame.contains(NSEvent.mouseLocation) }) ?? NSScreen.main {
            let area = screen.visibleFrame
            panel.setFrameOrigin(NSPoint(x: area.midX - 230, y: area.midY - 230))
        }
    }
}

private struct RadialOverlayRootView: View {
    @ObservedObject var state: RadialOverlayState

    var body: some View {
        Group {
            switch state.content {
            case .hidden:
                Color.clear
            case .wheel(let items, let index, let rotation, let preview):
                Wheel(items: items, index: index, rotation: rotation, preview: preview)
            case .notification(let title, let ok, let message):
                VStack(spacing: 10) {
                    Text(title)
                        .font(.system(size: 13, weight: .semibold))
                        .foregroundColor(ok ? Color(red: 0.82, green: 0.78, blue: 1) : .orange)
                    Text(message)
                        .font(.title3.weight(.semibold))
                        .foregroundColor(.white)
                        .lineLimit(2)
                        .multilineTextAlignment(.center)
                        .frame(maxWidth: 276)
                }
                .padding(.horizontal, 22)
                .padding(.vertical, 18)
                .background(
                    Color(red: 0.106, green: 0.098, blue: 0.176).opacity(0.95),
                    in: RoundedRectangle(cornerRadius: 22)
                )
                .overlay(
                    RoundedRectangle(cornerRadius: 22)
                        .stroke(.white.opacity(0.24), lineWidth: 1)
                )
                .shadow(color: .black.opacity(0.28), radius: 14, y: 8)
            }
        }
        .frame(width: 460, height: 460)
    }
}

private struct Wheel: View {
    let items: [RadialItem]
    let index: Int
    let rotation: Double
    let preview: Bool

    private func title(_ i: Int) -> String? {
        guard items.indices.contains(i), items[i].action != "None" else { return nil }
        return items[i].label.isEmpty ? items[i].action : items[i].label
    }

    private func degrees(_ i: Int) -> Double { Double(i) * 45 + rotation }

    private var trail: some View {
        Path { path in
            for i in 0..<8 where title(i) != nil {
                let span = title((i + 1) % 8) != nil ? 45.0 : (title((i + 2) % 8) != nil ? 90.0 : 0)
                guard span > 0 else { continue }
                let start = degrees(i) - 90
                var arc = Path()
                arc.addArc(
                    center: CGPoint(x: 160, y: 160),
                    radius: 111,
                    startAngle: .degrees(start),
                    endAngle: .degrees(start + span),
                    clockwise: false
                )
                path.addPath(arc)
            }
        }
        .stroke(.white.opacity(0.6), style: StrokeStyle(lineWidth: 1.4, dash: [2, 6]))
    }

    private var hub: some View {
        let selected = title(index)
        return ZStack {
            Circle()
                .fill(Color(red: 0.106, green: 0.098, blue: 0.176).opacity(0.95))
                .overlay(Circle().stroke(.white.opacity(0.47), lineWidth: 1.3))
                .shadow(color: .black.opacity(0.22), radius: 12, y: 8)
            if selected != nil {
                Path { path in
                    path.move(to: CGPoint(x: 52, y: 6))
                    path.addLine(to: CGPoint(x: 60, y: -2))
                    path.addLine(to: CGPoint(x: 68, y: 6))
                    path.closeSubpath()
                }
                .fill(Color(red: 0.82, green: 0.78, blue: 1))
                .rotationEffect(.degrees(degrees(index)))
            }
            Text(preview ? "预览" : "RT")
                .font(.system(size: 11, weight: .bold))
                .foregroundColor(Color(red: 0.9, green: 0.87, blue: 1))
                .frame(width: 34, height: 18)
                .background(.white.opacity(0.13), in: RoundedRectangle(cornerRadius: 6))
                .offset(y: -32)
            Text(selected ?? (index < 0 ? "选择方向" : "未绑定"))
                .font(.system(size: 17, weight: .semibold))
                .foregroundColor(.white)
                .lineLimit(1)
                .minimumScaleFactor(0.75)
                .frame(width: 106)
                .offset(y: -2)
            Text(selected == nil ? "松开取消" : "松开执行")
                .font(.system(size: 12))
                .foregroundColor(Color(red: 0.78, green: 0.76, blue: 0.86))
                .offset(y: 23)
        }
        .frame(width: 120, height: 120)
    }

    var body: some View {
        ZStack {
            trail
            ForEach(0..<8, id: \.self) { i in
                if title(i) != nil {
                    let angle = degrees(i) * .pi / 180
                    WheelButton(item: items[i], active: i == index)
                        .offset(x: CGFloat(111 * sin(angle)), y: CGFloat(-111 * cos(angle)))
                }
            }
            hub
        }
        .frame(width: 320, height: 320)
    }
}

private struct WheelButton: View {
    let item: RadialItem
    let active: Bool

    private static let symbols = [
        "mic": "mic",
        "screenshot": "viewfinder",
        "switch": "rectangle.on.rectangle",
        "launcher": "magnifyingglass",
        "copy": "doc.on.doc",
        "paste": "doc.on.clipboard",
        "enter": "checkmark",
        "escape": "arrow.turn.down.left",
        "keyboard": "keyboard",
        "keyboard-mode": "rectangle.split.2x1",
    ]

    var body: some View {
        let size: CGFloat = active ? 66 : 56
        ZStack {
            if active {
                Circle()
                    .fill(.white.opacity(0.32))
                    .overlay(Circle().stroke(.white, lineWidth: 1.5))
                    .frame(width: 76, height: 76)
            }
            Circle()
                .fill(active ? Color(red: 0.412, green: 0.271, blue: 0.906) : .white.opacity(0.96))
                .frame(width: size, height: size)
                .overlay(Circle().stroke(.white.opacity(0.6)))
                .shadow(color: .black.opacity(0.22), radius: 12, y: 8)
            if item.id == "space" {
                Path { path in
                    path.move(to: CGPoint(x: 3, y: 10))
                    path.addLine(to: CGPoint(x: 3, y: 16))
                    path.addLine(to: CGPoint(x: 21, y: 16))
                    path.addLine(to: CGPoint(x: 21, y: 10))
                }
                .stroke(style: StrokeStyle(lineWidth: 1.8, lineCap: .round, lineJoin: .round))
                .frame(width: 24, height: 24)
            } else if let symbol = Self.symbols[item.id] {
                Image(systemName: symbol)
                    .font(.system(size: active ? 25 : 21, weight: .medium))
            } else {
                Text(item.label.isEmpty ? item.action : item.label)
                    .font(.caption.bold())
                    .lineLimit(1)
                    .frame(width: size - 10)
            }
        }
        .foregroundColor(active ? .white : Color(red: 0.21, green: 0.20, blue: 0.29))
    }
}
