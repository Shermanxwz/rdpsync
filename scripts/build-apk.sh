#!/usr/bin/env bash
set -euo pipefail
source "$(dirname "$0")/native-env.sh"
export JAVA_HOME="${JAVA_HOME:-/usr/lib/jvm/java-21-openjdk-amd64}"
cd "$PROJECT_DIR"
bash scripts/build-native.sh
./gradlew --no-daemon :app:testDebugUnitTest :app:lintDebug :app:assembleDebug :app:assembleRelease
python3 scripts/verify-apk.py app/build/outputs/apk/debug/app-debug.apk
python3 scripts/verify-apk.py app/build/outputs/apk/release/app-release.apk
mkdir -p releases
version="$(sed -nE 's/^[[:space:]]*versionName[[:space:]]*=[[:space:]]*"([0-9]+\.[0-9]+\.[0-9]+)"[[:space:]]*$/\1/p' app/build.gradle.kts)"
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]
flavor=development
if [[ "${RDPSYNC_REQUIRE_OFFICIAL_SIGNER:-0}" == 1 ]]; then
    flavor=official
fi
artifact="RdpSync-v${version}-android-${flavor}.apk"
cp app/build/outputs/apk/release/app-release.apk "releases/$artifact"
(cd releases && sha256sum "$artifact" | tee "$artifact.sha256")
