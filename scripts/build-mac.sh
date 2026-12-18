#!/usr/bin/env bash
# Steam Controller 桌面鼠 macOS 一键构建与 .app Bundle 组装脚本
#
# 用法：
#   ./scripts/build-mac.sh
# 可选环境变量：
#   SDL3_DYLIB=/opt/homebrew/lib/libSDL3.dylib   # 显式指定 libSDL3.dylib 路径
#   DESK_MOUSE_SIGN_IDENTITY="DeskMouse Local"   # 强烈建议配置固定本地自签证书名，防止重编译掉 TCC 权限
#   SKIP_TESTS=1                                 # 跳过 cargo clippy / cargo test

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
CORE_RS="${REPO_ROOT}/core-rs"
UI_MAC="${REPO_ROOT}/ui-mac"
DIST_DIR="${REPO_ROOT}/dist/mac"
APP_BUNDLE="${DIST_DIR}/SteamControllerDesk.app"

if [[ "$(uname -s)" != "Darwin" ]]; then
  echo "错误：scripts/build-mac.sh 必须在 macOS 上运行。" >&2
  exit 1
fi

echo "================ [1/4] Rust 核心检查、离线测试与 Release 编译 ================"
cd "${CORE_RS}"
if [[ "${SKIP_TESTS:-0}" != "1" ]]; then
  cargo clippy -p desk-core -p desk-steamsync -p desk-platform-mac -p desk-daemon --all-targets -- -D warnings
  cargo test -p desk-core -p desk-steamsync -p desk-platform-mac -p desk-daemon
fi
cargo build --release -p desk-daemon
DAEMON_BIN="${CORE_RS}/target/release/desk-daemon"
ls -lh "${DAEMON_BIN}"

echo "================ [2/4] 编译 SwiftUI 原生菜单栏薄壳 (ui-mac) ================"
cd "${UI_MAC}"
swift build -c release
SWIFT_BIN="$(swift build -c release --show-bin-path)/DeskMouseMac"
ls -lh "${SWIFT_BIN}"

echo "================ [3/4] 组装 SteamControllerDesk.app Bundle ================"
rm -rf "${APP_BUNDLE}"
mkdir -p "${APP_BUNDLE}/Contents/MacOS" "${APP_BUNDLE}/Contents/Frameworks" "${APP_BUNDLE}/Contents/Resources"

cp "${UI_MAC}/Resources/Info.plist.template" "${APP_BUNDLE}/Contents/Info.plist"
cp "${SWIFT_BIN}" "${APP_BUNDLE}/Contents/MacOS/DeskMouseMac"
cp "${DAEMON_BIN}" "${APP_BUNDLE}/Contents/MacOS/desk-daemon"
chmod +x "${APP_BUNDLE}/Contents/MacOS/DeskMouseMac" "${APP_BUNDLE}/Contents/MacOS/desk-daemon"

# 定位并内嵌 libSDL3.dylib（优先环境变量 -> Apple Silicon Homebrew -> Intel Homebrew）
SDL3_CANDIDATE="${SDL3_DYLIB:-}"
if [[ -z "${SDL3_CANDIDATE}" ]]; then
  for p in /opt/homebrew/lib/libSDL3.dylib /usr/local/lib/libSDL3.dylib; do
    if [[ -f "${p}" ]]; then
      SDL3_CANDIDATE="${p}"
      break
    fi
  done
fi

if [[ -n "${SDL3_CANDIDATE}" && -f "${SDL3_CANDIDATE}" ]]; then
  cp -L "${SDL3_CANDIDATE}" "${APP_BUNDLE}/Contents/Frameworks/libSDL3.dylib"
  chmod 755 "${APP_BUNDLE}/Contents/Frameworks/libSDL3.dylib"
  echo "已内嵌 libSDL3.dylib：${SDL3_CANDIDATE}"
else
  echo "警告：未找到 libSDL3.dylib；请执行 brew install sdl3 后重新打包，否则运行时将回退搜索系统库路径。" >&2
fi

echo "================ [4/4] 代码签名（保持 TCC 权限稳定） ================"
SIGN_ID="${DESK_MOUSE_SIGN_IDENTITY:--}"
if [[ "${SIGN_ID}" == "-" ]]; then
  echo "提示：未设置 DESK_MOUSE_SIGN_IDENTITY，暂用 ad-hoc 签名；建议在钥匙串创建固定本地代码签名证书并设置该环境变量，以免每次重编译后辅助功能/输入监控权限失效。"
fi
if [[ -f "${APP_BUNDLE}/Contents/Frameworks/libSDL3.dylib" ]]; then
  codesign --force --sign "${SIGN_ID}" "${APP_BUNDLE}/Contents/Frameworks/libSDL3.dylib"
fi
codesign --force --sign "${SIGN_ID}" "${APP_BUNDLE}/Contents/MacOS/desk-daemon"
codesign --force --deep --sign "${SIGN_ID}" "${APP_BUNDLE}"

echo "自检内置 desk-daemon schema..."
"${APP_BUNDLE}/Contents/MacOS/desk-daemon" --version
"${APP_BUNDLE}/Contents/MacOS/desk-daemon" schema --json >/dev/null

echo ""
echo "打包完成：${APP_BUNDLE}"
echo "运行方式：open \"${APP_BUNDLE}\""
