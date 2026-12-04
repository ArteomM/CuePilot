#!/bin/bash
# GitHub Actions, before build-macos.sh: puts Replio's code-signing certificate into a temporary keychain and passes
# it to the build as MAC_SIGN_IDENTITY (through $GITHUB_ENV).
#
# Why: macOS remembers the microphone and «Screen & System Audio Recording» permissions together with the app's
# signature. An ad-hoc signature is new in every build, so after an update macOS took Replio for another app: System
# Settings showed it allowed, yet Replio was refused and asked again. One certificate for all builds keeps the
# signature's requirement («identifier app.replio.desktop + this certificate») the same from version to version.
#
# The certificate: the repository secret MAC_SIGNING_P12 (replio-signing.p12.base64 from make-signing-cert.sh).
# Without it the build gets a one-off certificate: it works, but after installing it users allow Replio again
# (Replio clears the old entries itself, see MacPermissions.ResetStaleGrantsAfterUpdate).
set -euo pipefail
# Failures show up on the run's page, not only in the log.
trap 'echo "::error title=Signing certificate::line $LINENO: $BASH_COMMAND"' ERR

HERE="$(cd "$(dirname "$0")" && pwd)"
WORK="${RUNNER_TEMP:-/tmp}/replio-signing"
P12_PASSWORD="replio-signing"
rm -rf "$WORK"
mkdir -p "$WORK"

if [ -n "${MAC_SIGNING_P12:-}" ]; then
  printf '%s' "$MAC_SIGNING_P12" | base64 --decode > "$WORK/replio-signing.p12"
  echo "[signing] Replio's certificate from the MAC_SIGNING_P12 secret"
else
  echo "::warning title=No signing certificate::The MAC_SIGNING_P12 secret is missing, so this build is signed with a one-off certificate: after installing it, macOS asks for the microphone and screen permissions again."
  OPENSSL=openssl
  if command -v brew >/dev/null 2>&1 && [ -x "$(brew --prefix openssl@3 2>/dev/null)/bin/openssl" ]; then
    OPENSSL="$(brew --prefix openssl@3)/bin/openssl"
  fi
  OPENSSL="$OPENSSL" P12_PASSWORD="$P12_PASSWORD" bash "$HERE/make-signing-cert.sh" "$WORK" "Replio (one-off)"
fi

KEYCHAIN="$WORK/replio-signing.keychain-db"
KEYCHAIN_PASSWORD="$(uuidgen)"
security create-keychain -p "$KEYCHAIN_PASSWORD" "$KEYCHAIN"
security set-keychain-settings -lut 21600 "$KEYCHAIN"
security unlock-keychain -p "$KEYCHAIN_PASSWORD" "$KEYCHAIN"
security import "$WORK/replio-signing.p12" -k "$KEYCHAIN" -P "$P12_PASSWORD" -T /usr/bin/codesign
# codesign may use the key without a password prompt (there is no one to answer it on CI).
security set-key-partition-list -S apple-tool:,apple:,codesign: -s -k "$KEYCHAIN_PASSWORD" "$KEYCHAIN" >/dev/null
# shellcheck disable=SC2046
security list-keychains -d user -s "$KEYCHAIN" $(security list-keychains -d user | tr -d '"')

security find-identity -p codesigning "$KEYCHAIN"
IDENTITY="$(security find-identity -p codesigning "$KEYCHAIN" | awk '$1 ~ /^[0-9]+\)$/ && length($2) == 40 { print $2; exit }')"
if [ -z "$IDENTITY" ]; then
  echo "::error::No code-signing identity in the keychain after importing the certificate"
  exit 1
fi

# A test signature: codesign must accept the certificate before the long build starts.
cp /usr/bin/true "$WORK/signing-test"
if ! TEST_OUTPUT="$(codesign --force --timestamp=none --sign "$IDENTITY" "$WORK/signing-test" 2>&1)"; then
  # A self-signed certificate is not trusted by default; trust it for code signing on this runner only.
  echo "::warning title=Signing certificate::codesign refused it ($TEST_OUTPUT), trusting it for code signing on this runner"
  openssl pkcs12 -in "$WORK/replio-signing.p12" -passin "pass:$P12_PASSWORD" -nokeys -clcerts -out "$WORK/replio-signing-cert.pem"
  sudo security add-trusted-cert -d -r trustRoot -p codeSign -k /Library/Keychains/System.keychain "$WORK/replio-signing-cert.pem"
  codesign --force --timestamp=none --sign "$IDENTITY" "$WORK/signing-test"
fi

echo "MAC_SIGN_IDENTITY=$IDENTITY" >> "${GITHUB_ENV:-/dev/null}"
# The run's page shows which certificate signed it: Replio's own is 69ACA015219D92AD1DB5523F21154479BE4FEE36.
echo "::notice title=Signing certificate::$IDENTITY${MAC_SIGNING_P12:+ (from the MAC_SIGNING_P12 secret)}"
