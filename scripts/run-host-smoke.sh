#!/usr/bin/env bash
set -euo pipefail

if [[ $# -ne 4 ]]; then
  echo "Usage: $0 <project_path> <tfm> <port> <bucket_name>" >&2
  exit 1
fi

project_path="$1"
tfm="$2"
port="$3"
bucket_name="$4"

# R2 credentials are read from the environment so they are never stored in the repository.
# R2_ENDPOINT (full endpoint URL) and R2_JURISDICTION (eu, fedramp) are optional;
# R2_ACCOUNT_ID is required unless R2_ENDPOINT is set.
: "${R2_ACCESS_KEY_ID:?R2_ACCESS_KEY_ID must be set}"
: "${R2_SECRET_ACCESS_KEY:?R2_SECRET_ACCESS_KEY must be set}"
if [[ -z "${R2_ENDPOINT:-}" ]]; then
  : "${R2_ACCOUNT_ID:?R2_ACCOUNT_ID must be set when R2_ENDPOINT is not set}"
fi

project_dir="$(dirname "$project_path")"
local_settings="$project_dir/appsettings.Local.json"
local_settings_backup="$project_dir/appsettings.Local.json.smoke-backup"
log_file="$project_dir/smoke-${tfm}.log"
pid_file="$project_dir/smoke-${tfm}.pid"
base_url="http://127.0.0.1:${port}"
# Seconds to wait for the host to answer the health endpoint; override with SMOKE_BOOT_TIMEOUT_SECONDS.
boot_timeout_seconds="${SMOKE_BOOT_TIMEOUT_SECONDS:-180}"

# Throwaway backoffice account created by the unattended install of the smoke database.
# Umbraco signs users in with their email address.
smoke_user_name="smoke-admin"
smoke_user_email="smoke@example.local"
smoke_user_password="SmokePassword123!"

if [[ -e "$local_settings_backup" ]]; then
  echo "A previous backup exists at $local_settings_backup: restore or remove it before running the smoke test." >&2
  exit 1
fi

cleanup() {
  if [[ -f "$pid_file" ]]; then
    pid="$(cat "$pid_file")"
    if kill -0 "$pid" 2>/dev/null; then
      kill "$pid" || true
      wait "$pid" 2>/dev/null || true
    fi
    rm -f "$pid_file"
  fi

  if [[ -n "${cookie_jar:-}" ]]; then
    rm -f "$cookie_jar"
  fi

  # Restore the developer's local settings, or remove the generated file when none existed.
  if [[ -f "$local_settings_backup" ]]; then
    mv -f "$local_settings_backup" "$local_settings"
  else
    rm -f "$local_settings"
  fi
}

# The existing local settings are kept aside and restored on exit, whatever the outcome of the smoke test.
if [[ -f "$local_settings" ]]; then
  cp -p "$local_settings" "$local_settings_backup"
fi

trap cleanup EXIT

cat > "$local_settings" <<JSON
{
  "ConnectionStrings": {
    "umbracoDbDSN": "Data Source=|DataDirectory|/Smoke.${tfm}.sqlite.db;Cache=Shared;Foreign Keys=True;Pooling=True",
    "umbracoDbDSN_ProviderName": "Microsoft.Data.Sqlite"
  },
  "Umbraco": {
    "CMS": {
      "Unattended": {
        "InstallUnattended": true,
        "UnattendedUserName": "${smoke_user_name}",
        "UnattendedUserEmail": "${smoke_user_email}",
        "UnattendedUserPassword": "${smoke_user_password}"
      }
    },
    "Storage": {
      "CloudflareR2": {
        "Media": {
          "BucketName": "${bucket_name}"
        }
      }
    }
  }
}
JSON

AF_SMOKE_TESTS=1 \
CloudflareR2__AccountId="${R2_ACCOUNT_ID:-}" \
CloudflareR2__AccessKeyId="$R2_ACCESS_KEY_ID" \
CloudflareR2__SecretAccessKey="$R2_SECRET_ACCESS_KEY" \
CloudflareR2__Jurisdiction="${R2_JURISDICTION:-}" \
CloudflareR2__Endpoint="${R2_ENDPOINT:-}" \
ASPNETCORE_ENVIRONMENT=Development \
  dotnet run --project "$project_path" -c Release -f "$tfm" --no-build --urls "$base_url" > "$log_file" 2>&1 &

echo $! > "$pid_file"

echo "Waiting for host on port ${port}..."
for _ in $(seq 1 "$boot_timeout_seconds"); do
  if curl -fsS "$base_url/smoke/health" >/dev/null 2>&1; then
    break
  fi
  sleep 1
done

if ! curl -fsS "$base_url/smoke/health" >/dev/null 2>&1; then
  echo "Host failed to boot for ${project_path} (${tfm})." >&2
  cat "$log_file" >&2 || true
  exit 1
fi

# The media upload endpoint must reject anonymous requests without writing to R2.
anonymous_status="$(curl -sS -o /dev/null -w '%{http_code}' -X POST "$base_url/smoke/media-upload")"
if [[ "$anonymous_status" != "401" ]]; then
  echo "Media upload smoke test failed: an anonymous request returned HTTP ${anonymous_status} instead of 401." >&2
  cat "$log_file" >&2 || true
  exit 1
fi

# The backoffice login endpoint issues the sign-in cookie that authenticates the upload request.
# curl sends the secure cookie over plain HTTP because the host is a loopback address.
cookie_jar="$(mktemp)"
# The credentials are passed on standard input, so they do not appear in the process list.
login_status="$(printf '{"username":"%s","password":"%s"}' "$smoke_user_email" "$smoke_user_password" | \
  curl -sS -o /dev/null -w '%{http_code}' -c "$cookie_jar" \
  -H 'Content-Type: application/json' \
  --data @- \
  "$base_url/umbraco/management/api/v1/security/back-office/login")"
if [[ "$login_status" != "200" ]]; then
  echo "Backoffice login of the smoke user failed with HTTP ${login_status}." >&2
  cat "$log_file" >&2 || true
  exit 1
fi

response="$(curl -fsS -b "$cookie_jar" -X POST "$base_url/smoke/media-upload")"
echo "$response"

if [[ "$response" != *'"status":"ok"'* || "$response" != *'"content":"smoke-upload"'* ]]; then
  echo "Media upload smoke test failed: unexpected response." >&2
  cat "$log_file" >&2 || true
  exit 1
fi

echo "Smoke test passed for ${project_path} (${tfm})."
