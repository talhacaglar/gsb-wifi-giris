#!/bin/sh
# GSB WiFi Giris - Linux kurulumu (yalnizca kendi kullanicin icin, root gerekmez).
#   sh kur.sh            kur / guncelle
#   sh kur.sh --kaldir   kaldir
set -e

BIN="$HOME/.local/bin/gsbgiris"
APPS="${XDG_DATA_HOME:-$HOME/.local/share}/applications"
DESKTOP_FILE="$APPS/gsbgiris.desktop"
DESKTOP_DIR="$(xdg-user-dir DESKTOP 2>/dev/null || echo "$HOME/Desktop")"
HERE="$(cd "$(dirname "$0")" && pwd)"

if [ "$1" = "--kaldir" ]; then
    rm -f "$BIN" "$DESKTOP_FILE" "$DESKTOP_DIR/gsbgiris.desktop"
    command -v secret-tool >/dev/null 2>&1 && secret-tool clear service gsbgiris kind bilgiler 2>/dev/null || true
    rm -rf "${XDG_CONFIG_HOME:-$HOME/.config}/gsbgiris" "${XDG_STATE_HOME:-$HOME/.local/state}/gsbgiris"
    echo "Kaldirildi."
    exit 0
fi

if ! command -v python3 >/dev/null 2>&1; then
    echo "python3 bulunamadi. Once kur: sudo apt install python3  (Fedora: sudo dnf install python3)"
    exit 1
fi

mkdir -p "$(dirname "$BIN")" "$APPS"
install -m 755 "$HERE/gsbgiris.py" "$BIN"

cat > "$DESKTOP_FILE" <<EOF
[Desktop Entry]
Type=Application
Name=GSB WiFi Giriş
Comment=GSB WiFi portalına giriş yap, sonra VPN'i (WARP/WireGuard) aç
Exec=env GSBGIRIS_PENCERE=1 python3 "$BIN"
Icon=network-wireless
Terminal=true
Categories=Network;
EOF
chmod +x "$DESKTOP_FILE"

if [ -d "$DESKTOP_DIR" ]; then
    cp "$DESKTOP_FILE" "$DESKTOP_DIR/gsbgiris.desktop"
    chmod +x "$DESKTOP_DIR/gsbgiris.desktop"
    # GNOME: masaustu kisayolunu "guvenilir" isaretle (yoksa ilk tiklamada sorar)
    command -v gio >/dev/null 2>&1 && gio set "$DESKTOP_DIR/gsbgiris.desktop" metadata::trusted true 2>/dev/null || true
fi

echo "Kuruldu:"
echo "  Program : $BIN"
echo "  Menu    : GSB WiFi Giriş"
[ -d "$DESKTOP_DIR" ] && echo "  Masaustu: $DESKTOP_DIR/gsbgiris.desktop"
command -v secret-tool >/dev/null 2>&1 || echo "  Not: secret-tool yok; TC/sifre yalnizca senin okuyabilecegin dosyada tutulur (Ubuntu: sudo apt install libsecret-tools)."
echo
echo "Ilk calistirmada TC ve portal sifresini bir kez sorar. Simdi calistirmak icin: gsbgiris"
