#!/bin/sh
# Instala RTK (edição OSS/Apache) e Caveman com versões pinadas.
# Usado pelo Dockerfile; também pode rodar manualmente em Linux/macOS.
# CAVEMAN_SKIP_BINARY_DOWNLOAD=true exige os companions Go já presentes no PATH;
# o Dockerfile usa esse modo quando fornece binários compilados com toolchain corrigido.
set -eu

ORIGINAL_PATH=$PATH
RTK_VERSION=${RTK_VERSION:-v1.3.0}
CAVEMAN_VERSION=${CAVEMAN_VERSION:-5.1.0}
RTK_EDITION=${RTK_EDITION:-oss}
if [ -z "${RTK_INSTALL_DIR+x}" ]; then
    if [ -w /usr/local/bin ]; then
        RTK_INSTALL_DIR=/usr/local/bin
    else
        RTK_INSTALL_DIR="$HOME/.local/bin"
    fi
fi

need_cmd() {
    if ! command -v "$1" >/dev/null 2>&1; then
        echo "erro: comando obrigatório não encontrado: $1" >&2
        exit 1
    fi
}

need_cmd curl
need_cmd tar
if ! command -v sha256sum >/dev/null 2>&1 && ! command -v shasum >/dev/null 2>&1; then
    echo "erro: sha256sum ou shasum é obrigatório" >&2
    exit 1
fi
need_cmd npm
need_cmd node

case "$(uname -s)" in
    Linux) rtk_os=linux ;;
    Darwin) rtk_os=darwin ;;
    *) echo "erro: sistema operacional não suportado: $(uname -s)" >&2; exit 1 ;;
esac

case "$(uname -m)" in
    x86_64|amd64) rtk_arch=x86_64 ;;
    arm64|aarch64) rtk_arch=aarch64 ;;
    *) echo "erro: arquitetura não suportada: $(uname -m)" >&2; exit 1 ;;
esac

if [ "$rtk_os" = linux ]; then
    rtk_target="${rtk_arch}-unknown-linux-musl"
else
    rtk_target="${rtk_arch}-apple-darwin"
fi

if [ "$RTK_EDITION" = oss ]; then
    rtk_asset_prefix=rtk-oss
else
    rtk_asset_prefix=rtk
fi

rtk_asset="${rtk_asset_prefix}-${rtk_target}.tar.gz"
rtk_base_url="https://github.com/rtk-ai/rtk/releases/download/${RTK_VERSION}"
tmp_dir=$(mktemp -d)
trap 'rm -rf "$tmp_dir"' EXIT HUP INT TERM

echo "[token-optimizers] instalando RTK ${RTK_VERSION} (${RTK_EDITION}, ${rtk_target})"
curl --proto '=https' --proto-redir '=https' -fsSL "${rtk_base_url}/checksums.txt" -o "${tmp_dir}/checksums.txt"
curl --proto '=https' --proto-redir '=https' -fsSL "${rtk_base_url}/${rtk_asset}" -o "${tmp_dir}/${rtk_asset}"

expected=$(awk -v asset="$rtk_asset" '$2 == asset { print $1 }' "${tmp_dir}/checksums.txt")
if [ -z "$expected" ]; then
    echo "erro: checksum não encontrado para ${rtk_asset}" >&2
    exit 1
fi
if command -v sha256sum >/dev/null 2>&1; then
    actual=$(sha256sum "${tmp_dir}/${rtk_asset}" | awk '{ print $1 }')
else
    actual=$(shasum -a 256 "${tmp_dir}/${rtk_asset}" | awk '{ print $1 }')
fi
if [ "$expected" != "$actual" ]; then
    echo "erro: checksum inválido para ${rtk_asset}" >&2
    exit 1
fi

if tar -tzf "${tmp_dir}/${rtk_asset}" | grep -qE '^/|(^|/)\.\.(/|$)'; then
    echo "erro: archive RTK contém path inseguro" >&2
    exit 1
fi
tar -xzf "${tmp_dir}/${rtk_asset}" -C "$tmp_dir"
mkdir -p "$RTK_INSTALL_DIR"
install -m 0755 "${tmp_dir}/rtk" "${RTK_INSTALL_DIR}/rtk"
PATH="${RTK_INSTALL_DIR}:$PATH"
export PATH

echo "[token-optimizers] instalando Caveman ${CAVEMAN_VERSION}"
npm install -g "@caveman-ai/cli@${CAVEMAN_VERSION}"
npm_prefix=$(npm prefix -g)
if [ -x "${npm_prefix}/bin/caveman" ]; then
    PATH="${npm_prefix}/bin:$PATH"
    export PATH
fi
if [ -x "${npm_prefix}/bin/caveman" ] && [ -w /usr/local/bin ] \
    && [ "${npm_prefix}/bin" != /usr/local/bin ]; then
    ln -sf "${npm_prefix}/bin/caveman" /usr/local/bin/caveman
fi
if ! command -v caveman >/dev/null 2>&1; then
    echo "erro: caveman instalado, mas não está no PATH" >&2
    exit 1
fi
if [ "${CAVEMAN_SKIP_BINARY_DOWNLOAD:-false}" = "true" ]; then
    for caveman_bin in caveman-proxy caveman-engine caveman-mcp cavemem caveman-browse caveman-shrink; do
        if ! command -v "$caveman_bin" >/dev/null 2>&1; then
            echo "erro: ${caveman_bin} não está no PATH e o download do Caveman foi desativado" >&2
            exit 1
        fi
    done
else
    caveman setup --install --json

    caveman_home=${CAVEMAN_HOME:-"$HOME/.caveman"}
    if [ ! -x "${caveman_home}/bin/caveman-engine" ]; then
        echo "erro: caveman-engine não foi instalado em ${caveman_home}/bin" >&2
        exit 1
    fi
fi

rtk --version >/dev/null
caveman --version >/dev/null

warn_if_dir_missing_from_original_path() {
    dir=$1
    case ":${ORIGINAL_PATH}:" in
        *":${dir}:"*) ;;
        *) echo "aviso: adicione ${dir} ao PATH para uso fora deste instalador" >&2 ;;
    esac
}
warn_if_dir_missing_from_original_path "$RTK_INSTALL_DIR"
warn_if_dir_missing_from_original_path "$(dirname "$(command -v caveman)")"

echo "[token-optimizers] RTK e Caveman instalados e validados"
