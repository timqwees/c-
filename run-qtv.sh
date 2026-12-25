#!/bin/zsh

set -e

cd "$(dirname "$0")"

export DOTNET_ROOT=/opt/homebrew/opt/dotnet/libexec
export JAVA_HOME=/opt/homebrew/opt/openjdk@21/libexec/openjdk.jdk/Contents/Home

ADB="$HOME/Library/Android/sdk/platform-tools/adb"
EMULATOR="$HOME/Library/Android/sdk/emulator/emulator"
APK="StudentVpn/bin/Debug/net10.0-android/com.student.vpn-Signed.apk"

echo "Сборка QTV..."
dotnet build StudentVpn/StudentVpn.csproj \
  -f net10.0-android \
  -c Debug \
  -p:JavaSdkDirectory="$JAVA_HOME" \
  -p:AndroidRuntimeType=Mono \
  --nologo

if ! "$ADB" devices | grep -q 'emulator-.*device'; then
  echo "Запуск Pixel 7..."
  nohup "$EMULATOR" -avd Pixel_7 -no-snapshot \
    -dns-server 1.1.1.1,8.8.8.8 \
    >/tmp/qtv-emulator.log 2>&1 </dev/null &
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
