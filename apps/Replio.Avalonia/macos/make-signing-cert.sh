#!/bin/bash
# Makes Replio's own code-signing certificate: self-signed (not Apple's), valid for 25 years.
#
#   apps/Replio.Avalonia/macos/make-signing-cert.sh <folder> [name]
#
# Result in <folder>: replio-signing.p12 (certificate + private key, password «replio-signing») and
# replio-signing.p12.base64, the text for the GitHub secret MAC_SIGNING_P12 (Settings → Secrets and variables →
# Actions). Keep the .p12: macOS remembers the microphone and screen permissions together with this certificate,
# so a new certificate means every user allows Replio once more.
#
# Made once for the releases; ci-signing.sh also uses it for a one-off certificate when the secret is missing.
# OPENSSL: the openssl to use (OpenSSL 3 or LibreSSL).
set -euo pipefail

OUT="${1:?usage: make-signing-cert.sh <folder> [name]}"
NAME="${2:-Replio}"
OPENSSL="${OPENSSL:-openssl}"
P12_PASSWORD="${P12_PASSWORD:-replio-signing}"

mkdir -p "$OUT"
CONFIG="$OUT/replio-signing.cnf"
cat > "$CONFIG" <<CNF
[req]
distinguished_name = dn
x509_extensions = ext
prompt = no
[dn]
CN = $NAME
O = Replio
[ext]
basicConstraints = critical, CA:false
keyUsage = critical, digitalSignature
extendedKeyUsage = critical, codeSigning
subjectKeyIdentifier = hash
CNF

"$OPENSSL" req -new -x509 -newkey rsa:2048 -nodes -sha256 -days 9125 -config "$CONFIG" \
  -keyout "$OUT/replio-signing.key" -out "$OUT/replio-signing.pem"
# SHA-1/3DES packing: the one the macOS keychain imports on every version.
"$OPENSSL" pkcs12 -export -name "$NAME" -inkey "$OUT/replio-signing.key" -in "$OUT/replio-signing.pem" \
  -keypbe PBE-SHA1-3DES -certpbe PBE-SHA1-3DES -macalg sha1 -passout "pass:$P12_PASSWORD" -out "$OUT/replio-signing.p12"
base64 < "$OUT/replio-signing.p12" | tr -d '\n' > "$OUT/replio-signing.p12.base64"
rm -f "$OUT/replio-signing.key" "$CONFIG"
echo "[signing] $OUT/replio-signing.p12 ($("$OPENSSL" x509 -in "$OUT/replio-signing.pem" -noout -fingerprint -sha1))"
