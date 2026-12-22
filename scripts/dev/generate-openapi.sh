#!/usr/bin/env bash
# Regenerates contracts/openapi.json, the description of the /v1 API (FR-API-018), and contracts/openapi.admin.json,
# the description of the admin API /admin/v1 (E14).
# Run it inside the dev container. With --check it changes nothing and fails when the committed file is out of date.
# The build starts the host without ports and background services; no database is needed.
set -euo pipefail

cd "$(dirname "$0")/../.."
out=$(mktemp -d)
trap 'rm -rf "$out"' EXIT

# Own output folders: an incremental build would skip the document, and a running dev host must not be disturbed.
ASPNETCORE_ENVIRONMENT="${ASPNETCORE_ENVIRONMENT:-Development}" dotnet build src/Colorfly.Agent.Api \
  --nologo --verbosity quiet --no-incremental \
  -p:OpenApiGenerateDocuments=true -p:OpenApiDocumentsDirectory="$out"

# One document per API: /v1 (FR-API-018) and /admin/v1 (E14 §5.1, TC-ADM-069).
status=0
for pair in "openapi.json:contracts/openapi.json" "openapi_admin.json:contracts/openapi.admin.json"; do
  generated="$out/${pair%%:*}"
  target="${pair#*:}"
  if [ ! -s "$generated" ]; then
    echo "No OpenAPI document $(basename "$generated") was generated." >&2
    exit 1
  fi

  # Same formatting on every machine, with a line end after the last line.
  jq . "$generated" > "$out/formatted.json"

  if [ "${1:-}" = "--check" ]; then
    if ! diff -u "$target" "$out/formatted.json"; then
      echo "$target is out of date: run scripts/dev/generate-openapi.sh and commit the result." >&2
      status=1
    else
      echo "$target is up to date."
    fi
  else
    cp "$out/formatted.json" "$target"
    echo "Wrote $target."
  fi
done
exit "$status"
