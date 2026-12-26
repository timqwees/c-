#!/bin/zsh

set -e

cd "$(dirname "$0")"

export DOTNET_ROOT=/opt/homebrew/opt/dotnet/libexec
export JAVA_HOME=/opt/homebrew/opt/openjdk@21/libexec/openjdk.jdk/Contents/Home

ADB="$HOME/Library/Android/sdk/platform-tools/adb"
EMULATOR="$HOME/Library/Android/sdk/emulator/emulator"
APK="StudentVpn/bin/Debug/net10.0-android/com.student.vpn-Signed.apk"
export ANDROID_EMULATOR_WAIT_TIME_BEFORE_KILL=0

echo "Сборка QTV..."
dotnet build StudentVpn/StudentVpn.csproj \
  -f net10.0-android \
  -c Debug \
  -p:JavaSdkDirectory="$JAVA_HOME" \
  -p:AndroidRuntimeType=Mono \
  --nologo

if ! "$ADB" devices | grep -q 'emulator-.*device'; then
  echo "Запуск Pixel 7..."
  "$ADB" start-server >/dev/null
  # Запускаем в отдельном окне Terminal: macOS не завершит эмулятор
  # вместе с launcher-скриптом или закрытием текущего shell.
   EMULATOR_CMD="$EMULATOR -avd Pixel_7 -no-snapshot-load -no-snapshot-save -no-boot-anim -no-metrics -dns-server 1.1.1.1,8.8.8.8"
   osascript -e 'on run argv' \
     -e 'tell application "Terminal" to do script (item 1 of argv)' \
     -e 'end run' "$EMULATOR_CMD" >/dev/null
fi

until "$ADB" devices | grep -q 'emulator-.*device'; do
  sleep 2
done

until [[ "$("$ADB" shell getprop sys.boot_completed 2>/dev/null | tr -d '\r')" == "1" ]]; do
  sleep 2
done

echo "Установка и запуск QTV..."
"$ADB" install -r "$APK" >/dev/null
"$ADB" shell am force-stop com.student.vpn
"$ADB" shell monkey -p com.student.vpn 1 >/dev/null

echo "QTV запущен."

