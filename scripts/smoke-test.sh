#!/usr/bin/env bash
# End-to-end check of a running API: JSON binding, auth, database and serialization on real requests.
#   scripts/smoke-test.sh http://127.0.0.1:8080
# Registers a throwaway user, so run it against a scratch database only (CI's Postgres service), never prod.
set -euo pipefail

base="${1:?usage: smoke-test.sh <base-url>}"
email="smoke-$(date +%s)-$RANDOM@example.com"
device="smoke-device-$RANDOM"
fail=0

# check <name> <expected-status> <curl args...>; the body is left in $body for the next assertion.
check() {
  local name=$1 want=$2; shift 2
  local out; out=$(curl -s -o /tmp/smoke-body -w '%{http_code}' "$@") || out=000
  body=$(cat /tmp/smoke-body)
  if [[ "$out" == "$want" ]]; then echo "ok   $name"; else echo "FAIL $name: wanted $want, got $out: ${body:0:200}"; fail=1; fi
}
has() { # has <name> <substring>
  if [[ "$body" == *"$2"* ]]; then echo "ok   $1"; else echo "FAIL $1: missing $2 in ${body:0:200}"; fail=1; fi
}
field() { python3 -c "import json,sys; d=json.loads(sys.argv[1]); print(eval('d'+sys.argv[2]))" "$body" "$1"; }

json=(-H 'Content-Type: application/json')

check "health" 200 "$base/health"
check "health/db without a token" 401 "$base/health/db"
check "status banner (public)" 200 "$base/rest/v1/status/banner"; has "banner body" '"banner"'
check "version policy (public)" 200 -D /tmp/smoke-headers "$base/rest/v1/app/version-policy?platform=ios"; has "policy body" '"policy"'
grep -qi '^etag:' /tmp/smoke-headers && echo "ok   etag header" || { echo "FAIL etag header"; fail=1; }
check "budgets without a token" 401 "$base/rest/v1/budgets"

check "register" 200 "${json[@]}" -X POST "$base/rest/v1/auth/register" \
  -d "{\"email\":\"$email\",\"password\":\"Sm0ke-Test-Passw0rd!\",\"firstName\":\"Smoke\",\"lastName\":\"Test\",\"countryCode\":\"US\",\"stateCode\":\"CA\",\"language\":\"en\",\"currency\":\"USD\",\"captchaToken\":\"\",\"deviceId\":\"$device\"}"
has "register token" '"accessToken"'
check "login with a wrong password" 400 "${json[@]}" -X POST "$base/rest/v1/auth/login" \
  -d "{\"email\":\"$email\",\"password\":\"wrong\",\"rememberMe\":false,\"deviceId\":\"$device\"}" || true
check "login" 200 "${json[@]}" -X POST "$base/rest/v1/auth/login" \
  -d "{\"email\":\"$email\",\"password\":\"Sm0ke-Test-Passw0rd!\",\"rememberMe\":false,\"deviceId\":\"$device\"}"
token=$(field "['accessToken']"); refresh=$(field "['refreshToken']")
auth=(-H "Authorization: Bearer $token")

check "health/db with a token" 200 "${auth[@]}" "$base/health/db"
check "current user" 200 "${auth[@]}" "$base/rest/v1/users/me"; has "user body" "$email"; has "sign-in fields" '"hasPassword":true'
check "create budget" 200 "${json[@]}" "${auth[@]}" -X POST "$base/rest/v1/budgets" -d '{"name":"Smoke budget","cycle":"monthly"}'
has "profile body" '"profile"'; has "period body" '"period"'
budget=$(field "['profile']['id']")
check "list budgets" 200 "${auth[@]}" "$base/rest/v1/budgets"; has "budget listed" "$budget"
check "fixed expense projection" 200 "${auth[@]}" "$base/rest/v1/budgets/$budget/fixed-expenses/projection"
check "plan scorecard" 200 "${auth[@]}" "$base/rest/v1/budgets/$budget/reports/plan-scorecard"
check "refresh token" 200 "${json[@]}" -X POST "$base/rest/v1/auth/refresh-token" -d "{\"refreshToken\":\"$refresh\",\"deviceId\":\"$device\"}"
has "refresh body" '"accessToken"'


check "forgot password for an unknown address" 200 "${json[@]}" -X POST "$base/rest/v1/auth/forgot-password" -d '{"email":"nobody-'"$email"'"}'
check "reset password with a wrong code" 400 "${json[@]}" -X POST "$base/rest/v1/auth/reset-password" -d '{"email":"'"$email"'","code":"000000","newPassword":"Sm0ke-Other-Passw0rd!"}'
check "change email with a wrong password" 400 "${json[@]}" "${auth[@]}" -X POST "$base/rest/v1/users/me/change-email" -d '{"newEmail":"other-'"$email"'","currentPassword":"wrong"}'
has "error body names" '"code"'
check "delete without proof" 400 "${json[@]}" "${auth[@]}" -X POST "$base/rest/v1/users/me/delete" -d '{}'
check "delete with a wrong password" 400 "${json[@]}" "${auth[@]}" -X POST "$base/rest/v1/users/me/delete" -d '{"currentPassword":"wrong"}'
check "delete with the password" 200 "${json[@]}" "${auth[@]}" -X POST "$base/rest/v1/users/me/delete" -d '{"currentPassword":"Sm0ke-Test-Passw0rd!"}'

exit $fail
