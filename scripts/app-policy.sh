#!/usr/bin/env bash
#
# Set, clear or show the forced-update minimum build (issue #169). Runs psql against the
# environment's DATABASE_URL from .env.<env>; the URL is never printed.
#
#   ./scripts/app-policy.sh show
#   ./scripts/app-policy.sh set ios 157 https://testflight.apple.com/join/XXXX
#   ./scripts/app-policy.sh clear ios
#   ./scripts/app-policy.sh set ios 157 <url> -e dev
#
# Raise the minimum only once that build is installable. Clients pick it up within ~2 minutes.

set -euo pipefail

cd "$(dirname "$0")/.."
ENV_NAME="prod"
ASSUME_YES=0
ARGS=()
while [[ $# -gt 0 ]]; do
    case "$1" in
        -e|--env) ENV_NAME="$2"; shift 2 ;;
        -y|--yes) ASSUME_YES=1; shift ;;
        -h|--help) sed -n 2,13p "$0"; exit 0 ;;
        *) ARGS+=("$1"); shift ;;
    esac
done

die() { echo "error: $*" >&2; exit 1; }
[[ ${#ARGS[@]} -ge 1 ]] || die "usage: app-policy.sh show | set <platform> <build> <url> | clear <platform>"

ENV_FILE=".env.$ENV_NAME"
[[ -f "$ENV_FILE" ]] || die "$ENV_FILE not found (run: make secrets-decrypt ENV=$ENV_NAME)"
DB_URL="$(grep -E '^DATABASE_URL=' "$ENV_FILE" | head -1 | cut -d= -f2- | tr -d "\"'")"
[[ -n "$DB_URL" ]] || die "DATABASE_URL missing in $ENV_FILE"
PSQL="${PSQL:-psql}"
command -v "$PSQL" >/dev/null || PSQL=/opt/homebrew/opt/libpq/bin/psql

# stderr is dropped: psql echoes a malformed connection string on error.
run() { "$PSQL" "$DB_URL" -v ON_ERROR_STOP=1 -X -q "$@" 2>/dev/null || die "database call failed"; }

confirm() {
    [[ "$ENV_NAME" != "prod" || "$ASSUME_YES" -eq 1 ]] && return 0
    read -r -p "$1 on PROD. Type 'yes' to continue: " answer </dev/tty
    [[ "$answer" == "yes" ]] || die "cancelled"
}

case "${ARGS[0]}" in
    show)
        run -c "SELECT platform, minimum_build, update_url, updated_at FROM app_version_policy ORDER BY platform"
        ;;
    set)
        [[ ${#ARGS[@]} -eq 4 ]] || die "usage: app-policy.sh set <platform> <build> <url>"
        PLATFORM="${ARGS[1]}"; BUILD="${ARGS[2]}"; URL="${ARGS[3]}"
        [[ "$PLATFORM" =~ ^(ios|android)$ ]] || die "platform must be ios or android"
        [[ "$BUILD" =~ ^[0-9]+$ && "$BUILD" -ge 1 ]] || die "build must be a positive integer"
        [[ "$URL" =~ ^(https|itms-beta|itms-apps):// ]] || die "url must start with https://, itms-beta:// or itms-apps://"
        [[ "$URL" != *"'"* ]] || die "url must not contain a quote"
        confirm "Set $PLATFORM minimum build to $BUILD"
        run -c "INSERT INTO app_version_policy (platform, minimum_build, update_url) VALUES ('$PLATFORM', $BUILD, '$URL')
                ON CONFLICT (platform) DO UPDATE SET minimum_build = EXCLUDED.minimum_build, update_url = EXCLUDED.update_url, updated_at = NOW()"
        echo "set $PLATFORM minimum build $BUILD"
        ;;
    clear)
        [[ ${#ARGS[@]} -eq 2 && "${ARGS[1]}" =~ ^(ios|android)$ ]] || die "usage: app-policy.sh clear <ios|android>"
        confirm "Remove the ${ARGS[1]} minimum build"
        run -c "DELETE FROM app_version_policy WHERE platform = '${ARGS[1]}'"
        echo "cleared ${ARGS[1]}"
        ;;
    *) die "unknown command '${ARGS[0]}'" ;;
esac
