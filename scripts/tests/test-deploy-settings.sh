#!/usr/bin/env bash
# Tests the step "Check the settings" of .github/workflows/deploy.yml by running its script: the settings of a working
# deployment pass, and one that Azure or the server's own start-up check would refuse later is named, by itself and
# without its value. Exits 1 on any failure.
set -euo pipefail
cd "$(dirname "$0")/../.."

step=$(mktemp)
trap 'rm -f "$step"' EXIT
tr -d '\r' < .github/workflows/deploy.yml | awk '
  /^      - / { inside = ($0 == "      - name: Check the settings"); script = 0; next }
  inside && $0 == "        run: |" { script = 1; next }
  inside && script { print substr($0, 11) }' > "$step"
if [ "$(wc -l < "$step")" -lt 20 ]; then echo "Found no script; has the layout of deploy.yml changed?"; exit 1; fi

a=11111111-1111-1111-1111-111111111111
b=ABCDEFab-2222-3333-4444-555555555555
zeros=00000000-0000-0000-0000-000000000000
failures=0

# Runs the step with the least a deployment has, and the NAME=value pairs given. GitHub gives an unset variable as empty.
run() {
  env -i PATH="$PATH" GITHUB_RUN_ATTEMPT=1 CHECKED_ATTEMPT=1 \
    AZURE_CLIENT_ID=$a AZURE_TENANT_ID=$a AZURE_SUBSCRIPTION_ID=$a AZURE_RESOURCE_GROUP=rg-taas-mcp \
    TAAS_ENTRA_CLIENT_ID=$b TAAS_EXTERNAL_EMAIL_DOMAINS=contoso.com TAAS_TICKETING_REGION=US \
    TAAS_NAME_PREFIX= TAAS_ENVIRONMENT= TAAS_MIN_REPLICAS= TAAS_DEFAULT_TIME_ZONE_ID= TAAS_PUBLIC_BASE_URL= \
    TAAS_SERVICE_ACCOUNT_ID= TAAS_SERVICE_ACCOUNT_NAME= TAAS_SERVICE_ACCOUNT_EMAIL= \
    TAAS_ACCEPTED_CLIENT_APPLICATION_IDS= TAAS_BLOCKED_CLIENT_APPLICATION_IDS= \
    "$@" bash --noprofile --norc -eo pipefail "$step" 2>&1
}

passes() {
  local out
  if out=$(run "$@") && [ -z "$out" ]; then echo "ok   passes: $*"; else echo "FAIL should pass: $* -> $out"; failures=$((failures + 1)); fi
}

# refuses SETTING [NAME=value...]: one error, which names the setting.
refuses() {
  local setting=$1 out
  shift
  if ! out=$(run "$@") && [ "$(grep -c '^::error::' <<< "$out")" = 1 ] && [ "$(wc -l <<< "$out")" = 1 ] && grep -q "$setting" <<< "$out"; then
    echo "ok   refused: $*"
  else
    echo "FAIL should be refused, naming $setting: $* -> $out"; failures=$((failures + 1))
  fi
}

passes
refuses 'Re-run all jobs' CHECKED_ATTEMPT=2
for name in AZURE_CLIENT_ID AZURE_TENANT_ID AZURE_SUBSCRIPTION_ID AZURE_RESOURCE_GROUP TAAS_ENTRA_CLIENT_ID TAAS_EXTERNAL_EMAIL_DOMAINS; do
  refuses "$name" "$name="
done
refuses TAAS_ENTRA_CLIENT_ID TAAS_ENTRA_CLIENT_ID=taas-mcp-server
refuses TAAS_TICKETING_REGION TAAS_TICKETING_REGION=us

for good in taasmcp abc a12 abcdefghijkl; do passes "TAAS_NAME_PREFIX=$good"; done
for bad in 123 1abc ab abcdefghijklm Abc a-bc 'abc ' $'abc\n'; do refuses TAAS_NAME_PREFIX "TAAS_NAME_PREFIX=$bad"; done
for good in prod 01; do passes "TAAS_ENVIRONMENT=$good"; done
for bad in p Prod te-st; do refuses TAAS_ENVIRONMENT "TAAS_ENVIRONMENT=$bad"; done
passes TAAS_MIN_REPLICAS=1
refuses TAAS_MIN_REPLICAS TAAS_MIN_REPLICAS=2

for good in https://mcp.contoso.com https://mcp.contoso.com/ http://localhost:8080 https://contoso.com:8443/help/desk; do
  passes "TAAS_PUBLIC_BASE_URL=$good"
done
for bad in mcp.contoso.com contoso.com:443 https:// https:///mcp ftp://contoso.com /mcp https://a..b https://contoso.com:99999 \
  'https://con toso.com' 'https://contoso.com ' 'https://contoso.com?x=1' $'https://contoso.com\nx'; do
  refuses TAAS_PUBLIC_BASE_URL "TAAS_PUBLIC_BASE_URL=$bad"
done

for good in America/Chicago Europe/Berlin America/Argentina/Buenos_Aires UTC Etc/GMT+5; do passes "TAAS_DEFAULT_TIME_ZONE_ID=$good"; done
# The server knows US/Central, an older name, but the machine that runs the workflow may not, so it is refused everywhere alike.
for bad in 'Central Standard Time' America/Chicgo America CST US/Central ../zoneinfo/UTC; do
  refuses TAAS_DEFAULT_TIME_ZONE_ID "TAAS_DEFAULT_TIME_ZONE_ID=$bad"
done

for name in TAAS_ACCEPTED_CLIENT_APPLICATION_IDS TAAS_BLOCKED_CLIENT_APPLICATION_IDS; do
  for good in "$a" "$a,$b" " $a , $b ,"; do passes "$name=$good"; done
  for bad in my-app "$a;$b" "$a $b" "$a,my-app" "$zeros" "$a,$zeros" "{$a}" "${a}1" $"$a"$'\nmy-app'; do refuses "$name" "$name=$bad"; done
done

account() { echo "TAAS_SERVICE_ACCOUNT_ID=$1" "TAAS_SERVICE_ACCOUNT_NAME=$2" "TAAS_SERVICE_ACCOUNT_EMAIL=$3"; }
passes $(account "$a" Bot help.desk+bot@mail.contoso.com)
passes $(account Bot@Contoso.com Bot bot@contoso.com)
for bad in "$(account '' Bot bot@contoso.com)" "$(account "$a" '' bot@contoso.com)" "$(account "$a" Bot '')" "$(account bot Bot bot@contoso.com)" \
  "$(account "$zeros" Bot bot@contoso.com)" "$(account other@contoso.com Bot bot@contoso.com)" "$(account "$a" Bot bot)" \
  "$(account "$a" Bot bot@contoso)" "$(account "$a" Bot .bot@contoso.com)" "$(account "$a" Bot bot@-contoso.com)" "$(account "$a" Bot bot@10.0.0.1)"; do
  refuses TAAS_SERVICE_ACCOUNT_ $bad
done

if [ "$failures" -gt 0 ]; then echo "$failures failed"; exit 1; fi
echo 'all passed'
