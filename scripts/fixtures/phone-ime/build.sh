#!/usr/bin/env bash
# SPDX-License-Identifier: MIT
set -euo pipefail
[[ "${GITHUB_ACTIONS:-}" == true && "${RUNNER_ENVIRONMENT:-}" == github-hosted ]]
src=$(cd "$(dirname "$0")" && pwd)
tools="$ANDROID_HOME/build-tools/35.0.0"
jar="$ANDROID_HOME/platforms/android-35/android.jar"
out=$(mktemp -d "$RUNNER_TEMP/ime-test.XXXXXX")
trap 'rm -rf -- "$out"' EXIT
mkdir "$out/classes"
javac -encoding UTF-8 -source 8 -target 8 -bootclasspath "$jar" -cp "$tools/core-lambda-stubs.jar" -d "$out/classes" "$src/Editor.java"
"$tools/d8" --min-api 30 --lib "$jar" --output "$out" "$out"/classes/org/rdpsync/fixture/*.class
"$tools/aapt2" link -I "$jar" --manifest "$src/AndroidManifest.xml" -o "$out/editor.apk"
(cd "$out"; zip -q editor.apk classes.dex)
keytool -genkeypair -alias disposable -keystore "$out/test.jks" -storepass disposable -keypass disposable -keyalg RSA -validity 2 -dname CN=Emulator
"$tools/apksigner" sign --ks "$out/test.jks" --ks-pass pass:disposable --out editor.apk "$out/editor.apk"
kotlinc app/src/main/java/com/rdp/sync/scrcpy/player/ScrcpyEditorFocus.kt \
  "$src/Check.kt" -include-runtime -d focus.jar
