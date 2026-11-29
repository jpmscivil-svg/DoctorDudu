#!/usr/bin/env bash
# G4c laboratory run on a DISPOSABLE emulator (CI only). Builds a synthetic fixture app (two versions), starts
# Doctor Dudu's private adb server (port 5038; USB, mDNS and emulator scanning off), connects to the emulator over
# TCP like a TV box, and runs the lab harness. Nothing here touches any real device.
set -euo pipefail
OUT="${1:-lab-out}"
mkdir -p "$OUT"
ADB="$ANDROID_HOME/platform-tools/adb"
BT=$(ls -d "$ANDROID_HOME"/build-tools/* | sort -V | tail -1)
PLAT=$(ls -d "$ANDROID_HOME"/platforms/android-* | sort -V | tail -1)
W=$(mktemp -d)
for v in 1 2; do
  cat > "$W/AndroidManifest.xml" <<XML
<manifest xmlns:android="http://schemas.android.com/apk/res/android" package="dev.doctordudu.fixture" android:versionCode="$v" android:versionName="$v">
  <uses-sdk android:minSdkVersion="21" android:targetSdkVersion="28"/>
  <application android:hasCode="false" android:debuggable="true" android:label="DD lab fixture"/>
</manifest>
XML
  "$BT/aapt2" link -o "$W/u$v.apk" --manifest "$W/AndroidManifest.xml" -I "$PLAT/android.jar"
  "$BT/zipalign" -f 4 "$W/u$v.apk" "$W/a$v.apk"
done
keytool -genkeypair -keystore "$W/lab.jks" -storepass labpass -keypass labpass -alias lab -keyalg RSA -keysize 2048 -validity 2 -dname CN=DoctorDuduLab -noprompt
for v in 1 2; do "$BT/apksigner" sign --ks "$W/lab.jks" --ks-pass pass:labpass --key-pass pass:labpass --out "$W/v$v.apk" "$W/a$v.apk"; done
"$ADB" version | head -2 | tee "$OUT/adb-version.txt"
"$ADB" kill-server || true
# Always give the emulator back to the default server at the end, so the runner can shut it down.
# The emulator is also stopped here (the runner's own shutdown has been seen to hang after it).
cleanup() {
  "$ADB" -P 5038 kill-server >/dev/null 2>&1 || true
  "$ADB" start-server >/dev/null 2>&1 || true
  sleep 3
  "$ADB" -s emulator-5554 emu kill >/dev/null 2>&1 || true
  sleep 8
  pkill -9 -f qemu-system >/dev/null 2>&1 || true
  pkill -9 -f crashpad_handler >/dev/null 2>&1 || true
}
trap cleanup EXIT
ADB_USB=0 ADB_MDNS=0 ADB_EMU=0 "$ADB" -P 5038 start-server
"$ADB" -P 5038 connect 127.0.0.1:5555
for i in $(seq 1 30); do "$ADB" -P 5038 -s 127.0.0.1:5555 get-state 2>/dev/null | grep -q device && break; sleep 2; done
"$ADB" -P 5038 devices -l
dotnet tools/DoctorDudu.Lab/bin/Release/net10.0/DoctorDudu.Lab.dll --adb "$ADB" --port 5038 --serial 127.0.0.1:5555 --apk1 "$W/v1.apk" --apk2 "$W/v2.apk" --out "$OUT"
