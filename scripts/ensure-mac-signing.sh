#!/usr/bin/env bash
# 为 Padhelm 生成或复用本机固定 macOS 代码签名证书。
#
# 签名资产全部保存在仓库内被 .gitignore 忽略的 `.local-signing/` 目录中：
# - deskmouse-local.p12           : 证书与私钥（PKCS#12，备份后可迁移到其他个人 Mac）
# - deskmouse-local.cer           : 导出公钥证书（PEM）
# - deskmouse-signing.keychain-db : 仅用于本应用签名的独立钥匙串（不污染登录钥匙串）
# - keychain.pass                 : 独立钥匙串与 .p12 的随机口令（chmod 600）
# - identity.env                  : 记录固定证书 SHA-1 指纹与 CN
#
# 幂等保证：
# - 已有 `.p12` 与钥匙串时直接复用，绝不重新生成证书，以保证每次重编译的
#   Designated Requirement 恒定不变，防止辅助功能/输入监控等 TCC 权限失效。
# - 若仅有 `.p12` 而钥匙串缺失，会从已有 `.p12` 重建钥匙串，证书指纹保持一致。

set -euo pipefail

if [[ "$(uname -s)" != "Darwin" ]]; then
  echo "错误：scripts/ensure-mac-signing.sh 必须在 macOS 上运行。" >&2
  exit 1
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
SIGN_DIR="${DESK_MOUSE_SIGNING_DIR:-${REPO_ROOT}/.local-signing}"

CERT_CN="${DESK_MOUSE_LOCAL_CERT_CN:-SteamControllerDesk Local Code Signing}"
P12_FILE="${SIGN_DIR}/deskmouse-local.p12"
CER_FILE="${SIGN_DIR}/deskmouse-local.cer"
PASS_FILE="${SIGN_DIR}/keychain.pass"
KEYCHAIN_FILE="${SIGN_DIR}/deskmouse-signing.keychain-db"
ENV_FILE="${SIGN_DIR}/identity.env"

umask 077

# 部分签名文件丢失时保留现场，避免更新时意外换证或覆盖原钥匙串。
if [[ -e "${P12_FILE}" || -e "${CER_FILE}" || -e "${KEYCHAIN_FILE}" || -e "${ENV_FILE}" ]]; then
  if [[ ! -s "${P12_FILE}" || ! -s "${PASS_FILE}" ]]; then
    echo "错误：本机签名材料不完整。请从备份恢复原 .p12 和 keychain.pass，或检查 DESK_MOUSE_SIGNING_DIR。未重建签名。" >&2
    exit 1
  fi
fi
mkdir -p "${SIGN_DIR}"
chmod 700 "${SIGN_DIR}"

if [[ ! -f "${PASS_FILE}" ]]; then
  openssl rand -hex 24 > "${PASS_FILE}"
  chmod 600 "${PASS_FILE}"
fi
KEYCHAIN_PASS="$(cat "${PASS_FILE}")"

# 1. 若尚无固定 .p12，则首次生成 10 年有效期的自签名代码签名证书
if [[ ! -f "${P12_FILE}" ]]; then
  echo "首次初始化本机固定代码签名证书：${CERT_CN}" >&2
  TMP_DIR="$(mktemp -d)"
  trap 'rm -rf "${TMP_DIR}"' EXIT

  EXT_CFG="${TMP_DIR}/codesign.cnf"
  KEY_FILE="${TMP_DIR}/deskmouse-local.key"
  cat > "${EXT_CFG}" <<EOF
[req]
distinguished_name = req_dn
x509_extensions = v3_codesign
prompt = no

[req_dn]
CN = ${CERT_CN}
O = DeskMouse Local Development
OU = Local macOS Packaging

[v3_codesign]
basicConstraints = critical, CA:TRUE, pathlen:0
keyUsage = critical, digitalSignature, keyCertSign
extendedKeyUsage = critical, codeSigning
subjectKeyIdentifier = hash
EOF

  openssl req -x509 -newkey rsa:2048 -nodes -sha256 -days 3650 \
    -config "${EXT_CFG}" \
    -keyout "${KEY_FILE}" \
    -out "${CER_FILE}" 2>/dev/null

  # 使用 -legacy 确保 macOS security import 在 OpenSSL 3.x 下稳定兼容 PKCS#12 加密算法
  if openssl pkcs12 -help 2>&1 | grep -q -- "-legacy"; then
    openssl pkcs12 -export -legacy \
      -inkey "${KEY_FILE}" \
      -in "${CER_FILE}" \
      -name "${CERT_CN}" \
      -passout "pass:${KEYCHAIN_PASS}" \
      -out "${P12_FILE}"
  else
    openssl pkcs12 -export \
      -inkey "${KEY_FILE}" \
      -in "${CER_FILE}" \
      -name "${CERT_CN}" \
      -passout "pass:${KEYCHAIN_PASS}" \
      -out "${P12_FILE}"
  fi

  chmod 600 "${P12_FILE}"
  chmod 644 "${CER_FILE}"
fi

# 若 .cer 缺失但 .p12 存在，补导出公钥证书
if [[ ! -f "${CER_FILE}" ]]; then
  if openssl pkcs12 -help 2>&1 | grep -q -- "-legacy"; then
    openssl pkcs12 -legacy -in "${P12_FILE}" -passin "pass:${KEYCHAIN_PASS}" -clcerts -nokeys -out "${CER_FILE}" 2>/dev/null
  else
    openssl pkcs12 -in "${P12_FILE}" -passin "pass:${KEYCHAIN_PASS}" -clcerts -nokeys -out "${CER_FILE}" 2>/dev/null
  fi
  chmod 644 "${CER_FILE}"
fi

CERT_SHA1="$(openssl x509 -in "${CER_FILE}" -noout -fingerprint -sha1 | sed 's/^.*=//;s/://g' | tr '[:lower:]' '[:upper:]')"

# 2. 创建或验证专用独立钥匙串，并导入固定 .p12（支持无弹窗 codesign）
NEED_REBUILD_KEYCHAIN=0
if [[ ! -f "${KEYCHAIN_FILE}" ]]; then
  NEED_REBUILD_KEYCHAIN=1
else
  security unlock-keychain -p "${KEYCHAIN_PASS}" "${KEYCHAIN_FILE}" >/dev/null 2>&1 || NEED_REBUILD_KEYCHAIN=1
  if [[ "${NEED_REBUILD_KEYCHAIN}" == "0" ]]; then
    if ! security find-identity -v -p codesigning "${KEYCHAIN_FILE}" 2>/dev/null | grep -qi "${CERT_SHA1}"; then
      # 自签未置为系统信任时 -v 可能过滤，退回到不带 -v 校验私钥+证书对是否就位
      if ! security find-identity -p codesigning "${KEYCHAIN_FILE}" 2>/dev/null | grep -qi "${CERT_SHA1}"; then
        NEED_REBUILD_KEYCHAIN=1
      fi
    fi
  fi
fi

if [[ "${NEED_REBUILD_KEYCHAIN}" == "1" ]]; then
  echo "重建专用本地签名钥匙串：${KEYCHAIN_FILE}" >&2
  rm -f "${KEYCHAIN_FILE}"
  security create-keychain -p "${KEYCHAIN_PASS}" "${KEYCHAIN_FILE}"
  security set-keychain-settings "${KEYCHAIN_FILE}"
  security unlock-keychain -p "${KEYCHAIN_PASS}" "${KEYCHAIN_FILE}"
  security import "${P12_FILE}" \
    -k "${KEYCHAIN_FILE}" \
    -P "${KEYCHAIN_PASS}" \
    -T /usr/bin/codesign \
    -T /usr/bin/security >/dev/null
  security set-key-partition-list \
    -S apple-tool:,apple:,codesign: \
    -s -k "${KEYCHAIN_PASS}" \
    "${KEYCHAIN_FILE}" >/dev/null
  chmod 600 "${KEYCHAIN_FILE}"
else
  security unlock-keychain -p "${KEYCHAIN_PASS}" "${KEYCHAIN_FILE}"
fi

# 3. 确认证书在用户级 Trust Settings 中具备 Code Signing 信任（否则 codesign 会报 no identity found）
if ! security find-identity -v -p codesigning "${KEYCHAIN_FILE}" 2>/dev/null | grep -qi "${CERT_SHA1}"; then
  echo "正在为本机固定签名证书添加用户级 Code Signing 信任（仅需一次性授权）..." >&2
  security add-trusted-cert -r trustRoot -p codeSign -k "${KEYCHAIN_FILE}" "${CER_FILE}"
fi

cat > "${ENV_FILE}" <<EOF
DESK_MOUSE_SIGN_SHA1="${CERT_SHA1}"
DESK_MOUSE_SIGN_CN="${CERT_CN}"
DESK_MOUSE_SIGN_KEYCHAIN="${KEYCHAIN_FILE}"
DESK_MOUSE_SIGN_P12="${P12_FILE}"
DESK_MOUSE_SIGN_CER="${CER_FILE}"
EOF
chmod 600 "${ENV_FILE}"

# 以 shell 可 eval 的形式输出签名上下文
cat "${ENV_FILE}"
