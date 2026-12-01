#!/usr/bin/env bash
set -euo pipefail

if [[ $# != 2 ]]; then
    echo "Verwendung: bash Sign-Release.sh <APK aus dem Build> <Ausgabeverzeichnis>" >&2
    exit 2
fi

unsigned_apk="$1"
output_dir="$2"
script_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
sdk_path="${ANDROID_HOME:-${ANDROID_SDK_ROOT:-}}"
build_tools="${sdk_path:?Das Android SDK fehlt.}/build-tools/36.0.0"
keystore="${WEBUNTIS_SIGNING_KEYSTORE:?Die Release-Schlüsseldatei fehlt.}"
password_file="${WEBUNTIS_SIGNING_PASSWORD_FILE:?Die Datei mit dem Signierkennwort fehlt.}"

expected_certificate="$(<"$script_dir/release-certificate.sha256")"
key_certificate="$(keytool -exportcert -storetype PKCS12 -alias webuntis-release \
    -keystore "$keystore" -storepass:file "$password_file" | sha256sum | cut -d ' ' -f 1)"
if [[ "$expected_certificate" != "$key_certificate" ]]; then
    echo "Das Zertifikat des Signierschlüssels stimmt nicht mit dem Release-Zertifikat überein." >&2
    exit 1
fi

project="$script_dir/WebUntisFehlzeitenMX.Android.csproj"
read -r package version_name version_code < <(python3 - "$project" <<'PY'
import sys
import xml.etree.ElementTree as ET

project = ET.parse(sys.argv[1])
print(*(project.findtext(f".//{field}") for field in ("ApplicationId", "ApplicationDisplayVersion", "ApplicationVersion")))
PY
)
badging="$("$build_tools/aapt" dump badging "$unsigned_apk")"
if [[ "$badging" != "package: name='$package' versionCode='$version_code' versionName='$version_name' "* ]] ||
    ! grep -Fxq "native-code: 'arm64-v8a'" <<< "$badging"; then
    echo "Paket-ID, Version oder Architektur der APK stimmt nicht mit dem Release überein." >&2
    exit 1
fi

work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT
unzip -p "$unsigned_apk" lib/arm64-v8a/libxamarin-app.so > "$work/libxamarin-app.so"
readelf --dyn-syms --wide "$work/libxamarin-app.so" > "$work/symbols"
if ! grep -q 'MainActivity_n_1onCreate' "$work/symbols"; then
    echo "Die native Android-Startmethode fehlt in der APK." >&2
    exit 1
fi

"$build_tools/zipalign" -f -P 16 4 "$unsigned_apk" "$work/aligned.apk"
"$build_tools/apksigner" sign --ks "$keystore" --ks-key-alias webuntis-release \
    --ks-pass "file:$password_file" --v4-signing-enabled false \
    --out "$work/signed.apk" "$work/aligned.apk"
"$build_tools/zipalign" -c -P 16 4 "$work/signed.apk"
"$build_tools/apksigner" verify --print-certs "$work/signed.apk" > "$work/verification"
actual_certificate="$(awk '/^Signer #1 certificate SHA-256 digest:/ { print $NF }' "$work/verification")"
if [[ "$actual_certificate" != "$expected_certificate" ]]; then
    echo "Die signierte APK trägt nicht das Release-Zertifikat." >&2
    exit 1
fi

mkdir -p -- "$output_dir"
release_apk="$output_dir/WebUntis-FehlzeitenMX-Android-$version_name-arm64.apk"
install -m 0644 "$work/signed.apk" "$release_apk"
printf '%s\n' "$release_apk"
