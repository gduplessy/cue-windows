#!/usr/bin/env bash
set -euo pipefail

REPO=""
TEMP_DIR=""

usage() {
  cat <<'EOF'
Usage: ./scripts/setup-github-signing.sh [--repo owner/name]

Interactive helper to configure Apple Developer ID code-signing and notarization
secrets on GitHub Actions for Cue releases.

Requirements:
  - macOS with a "Developer ID Application" certificate in your login Keychain
  - GitHub CLI (gh) authenticated with permission to manage repository secrets

Security guarantees:
  - Secret values are piped to `gh secret set` via stdin (never passed in argv)
  - Temporary export files live outside the repository with mode 0600 and are
    overwritten and removed automatically on exit
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --repo)
      if [[ $# -lt 2 || -z "$2" ]]; then
        echo "Error: --repo requires a value (e.g. maccman/cue)" >&2
        exit 1
      fi
      REPO="$2"
      shift 2
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    *)
      echo "Error: Unknown argument '$1'" >&2
      usage >&2
      exit 1
      ;;
  esac
done

shred_and_cleanup() {
  if [[ -n "$TEMP_DIR" && -d "$TEMP_DIR" ]]; then
    while IFS= read -r -d '' file; do
      local size
      size="$(stat -f%z "$file" 2>/dev/null || echo 0)"
      if [[ "$size" -gt 0 ]]; then
        dd if=/dev/zero of="$file" bs=1 count="$size" conv=notrunc >/dev/null 2>&1 || true
      fi
      rm -f "$file"
    done < <(find "$TEMP_DIR" -type f -print0 2>/dev/null)
    rm -rf "$TEMP_DIR"
  fi
}
trap shred_and_cleanup EXIT

require_cmd() {
  if ! command -v "$1" >/dev/null 2>&1; then
    echo "Error: Required command '$1' is not installed." >&2
    exit 1
  fi
}

require_cmd security
require_cmd gh
require_cmd base64
require_cmd openssl

if ! gh auth status >/dev/null 2>&1; then
  echo "Error: GitHub CLI is not authenticated. Run 'gh auth login' first." >&2
  exit 1
fi

if [[ -z "$REPO" ]]; then
  REPO="$(gh repo view --json nameWithOwner -q .nameWithOwner 2>/dev/null || true)"
fi
if [[ -z "$REPO" ]]; then
  read -r -p "GitHub repository (owner/name, e.g. maccman/cue): " REPO
fi
if [[ -z "$REPO" ]]; then
  echo "Error: Repository name cannot be empty." >&2
  exit 1
fi

echo ""
echo "Target GitHub repository: ${REPO}"
echo ""
echo "Scanning Keychain for Developer ID Application certificates..."

IDENTITIES=()
while IFS= read -r line; do
  [[ -n "$line" ]] && IDENTITIES+=("$line")
done < <(
  security find-identity -v -p codesigning 2>/dev/null \
    | sed -n 's/.*"\(Developer ID Application: [^"]*\)".*/\1/p' \
    | awk '!seen[$0]++'
)

SIGNING_IDENTITY=""
if [[ ${#IDENTITIES[@]} -gt 0 ]]; then
  echo "Found Developer ID Application identities:"
  for i in "${!IDENTITIES[@]}"; do
    printf "  [%d] %s\n" "$((i + 1))" "${IDENTITIES[$i]}"
  done
  echo ""
  read -r -p "Select identity number [1] (or paste a full identity name): " choice
  choice="${choice:-1}"
  if [[ "$choice" =~ ^[0-9]+$ ]] && (( choice >= 1 && choice <= ${#IDENTITIES[@]} )); then
    SIGNING_IDENTITY="${IDENTITIES[$((choice - 1))]}"
  else
    SIGNING_IDENTITY="$choice"
  fi
else
  echo "No 'Developer ID Application' identities were found in your Keychain."
  echo "Create/download one from developer.apple.com -> Certificates, IDs & Profiles,"
  echo "double-click to install into Keychain Access, or paste the exact identity name below."
  read -r -p "Signing identity (Developer ID Application: ...): " SIGNING_IDENTITY
fi

if [[ -z "$SIGNING_IDENTITY" ]]; then
  echo "Error: Signing identity cannot be empty." >&2
  exit 1
fi

echo ""
echo "Selected identity: ${SIGNING_IDENTITY}"
echo ""
echo "How would you like to provide the .p12 certificate bundle?"
echo "  [1] Export directly from your login Keychain into a temporary shredded file"
echo "  [2] Use an existing .p12 file already exported from Keychain Access"
read -r -p "Choose [1/2] (default: 1): " p12_mode
p12_mode="${p12_mode:-1}"

P12_PATH=""
P12_PASSWORD=""

if [[ "$p12_mode" == "1" ]]; then
  TEMP_DIR="$(mktemp -d "${TMPDIR:-/tmp}/cue-gh-signing.XXXXXX")"
  chmod 700 "$TEMP_DIR"
  P12_PATH="$TEMP_DIR/developer-id.p12"
  P12_PASSWORD="$(openssl rand -base64 24 | tr -d '\n')"

  echo ""
  echo "Exporting identity from login Keychain (macOS may prompt for your Keychain password)..."
  LOGIN_KEYCHAIN="$(security login-keychain | tr -d ' "')"
  if ! security export \
    -k "$LOGIN_KEYCHAIN" \
    -t identities \
    -f pkcs12 \
    -P "$P12_PASSWORD" \
    -o "$P12_PATH"; then
    echo ""
    echo "Automatic keychain export failed." >&2
    echo "Fallback: Open Keychain Access -> My Certificates -> right-click '${SIGNING_IDENTITY}'" >&2
    echo "-> Export as .p12, then re-run this script and choose option [2]." >&2
    exit 1
  fi
  chmod 600 "$P12_PATH"
elif [[ "$p12_mode" == "2" ]]; then
  read -r -p "Path to exported .p12 file: " raw_p12_path
  # Expand leading tilde if provided
  P12_PATH="${raw_p12_path/#\~/$HOME}"
  if [[ ! -f "$P12_PATH" ]]; then
    echo "Error: File not found: $P12_PATH" >&2
    exit 1
  fi
  read -r -s -p "Password for .p12 archive: " P12_PASSWORD
  echo ""
else
  echo "Error: Invalid selection '$p12_mode'" >&2
  exit 1
fi

echo ""
echo "Uploading Developer ID signing secrets to ${REPO}..."
base64 -i "$P12_PATH" | tr -d '\n' | gh secret set APPLE_CERTIFICATE_P12_BASE64 --repo "$REPO"
printf '%s' "$P12_PASSWORD" | gh secret set APPLE_CERTIFICATE_PASSWORD --repo "$REPO"
printf '%s' "$SIGNING_IDENTITY" | gh secret set APPLE_SIGNING_IDENTITY --repo "$REPO"
echo "Set APPLE_CERTIFICATE_P12_BASE64, APPLE_CERTIFICATE_PASSWORD, and APPLE_SIGNING_IDENTITY."

echo ""
echo "Configure Apple Notarization credentials? (Recommended for Gatekeeper-clean downloads)"
echo "  [1] App Store Connect API Key (recommended: ASC_KEY_ID, ASC_ISSUER_ID, ASC_PRIVATE_KEY_BASE64)"
echo "  [2] Apple ID + App-Specific Password (APPLE_ID, APPLE_TEAM_ID, APPLE_APP_SPECIFIC_PASSWORD)"
echo "  [3] Skip notarization secrets for now"
read -r -p "Choose [1/2/3] (default: 1): " notary_mode
notary_mode="${notary_mode:-1}"

case "$notary_mode" in
  1)
    read -r -p "App Store Connect Key ID (e.g. ABC123DEF4): " ASC_KEY_ID
    read -r -p "App Store Connect Issuer ID (UUID): " ASC_ISSUER_ID
    read -r -p "Path to AuthKey_<KEY_ID>.p8 file: " raw_p8_path
    P8_PATH="${raw_p8_path/#\~/$HOME}"
    if [[ -z "$ASC_KEY_ID" || -z "$ASC_ISSUER_ID" || ! -f "$P8_PATH" ]]; then
      echo "Error: Key ID, Issuer ID, and a valid .p8 file path are all required." >&2
      exit 1
    fi
    printf '%s' "$ASC_KEY_ID" | gh secret set ASC_KEY_ID --repo "$REPO"
    printf '%s' "$ASC_ISSUER_ID" | gh secret set ASC_ISSUER_ID --repo "$REPO"
    base64 -i "$P8_PATH" | tr -d '\n' | gh secret set ASC_PRIVATE_KEY_BASE64 --repo "$REPO"
    echo "Set ASC_KEY_ID, ASC_ISSUER_ID, and ASC_PRIVATE_KEY_BASE64."
    ;;
  2)
    read -r -p "Apple ID email: " APPLE_ID
    read -r -p "Apple Developer Team ID (10-char ID): " APPLE_TEAM_ID
    read -r -s -p "App-Specific Password (from appleid.apple.com): " APPLE_APP_SPECIFIC_PASSWORD
    echo ""
    if [[ -z "$APPLE_ID" || -z "$APPLE_TEAM_ID" || -z "$APPLE_APP_SPECIFIC_PASSWORD" ]]; then
      echo "Error: Apple ID, Team ID, and App-Specific Password are all required." >&2
      exit 1
    fi
    printf '%s' "$APPLE_ID" | gh secret set APPLE_ID --repo "$REPO"
    printf '%s' "$APPLE_TEAM_ID" | gh secret set APPLE_TEAM_ID --repo "$REPO"
    printf '%s' "$APPLE_APP_SPECIFIC_PASSWORD" | gh secret set APPLE_APP_SPECIFIC_PASSWORD --repo "$REPO"
    echo "Set APPLE_ID, APPLE_TEAM_ID, and APPLE_APP_SPECIFIC_PASSWORD."
    ;;
  3)
    echo "Skipped notarization secrets. Releases will still be signed with your Developer ID."
    ;;
  *)
    echo "Error: Invalid selection '$notary_mode'" >&2
    exit 1
    ;;
esac

echo ""
echo "Done! Temporary export files will be securely erased on exit."
echo "Cut a release with:"
echo "  git tag v1.0.0 && git push origin v1.0.0"
