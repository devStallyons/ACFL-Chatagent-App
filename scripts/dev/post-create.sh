#!/usr/bin/env bash
# devcontainer postCreateCommand: restore tools and packages, install the
# gitleaks pre-commit hook. Dev secrets come from the `certs` compose service
# (scripts/dev/init-secrets.sh), which runs before this container starts.
set -euo pipefail

cd "$(dirname "${BASH_SOURCE[0]}")/../.."

if [[ -f .config/dotnet-tools.json ]]; then
    dotnet tool restore
fi
dotnet restore --locked-mode

hooks_dir="$(git rev-parse --git-path hooks)"
mkdir -p "$hooks_dir"
cat >"$hooks_dir/pre-commit" <<'HOOK'
#!/usr/bin/env bash
# Installed by scripts/dev/post-create.sh: block commits that contain secrets.
# Uses gitleaks from the dev image; from the host, runs it in the dev container.
set -euo pipefail
args=(git --pre-commit --staged --redact --no-banner)
if command -v gitleaks >/dev/null 2>&1; then
    exec gitleaks "${args[@]}"
fi
cd "$(git rev-parse --show-toplevel)"
exec docker compose exec -T dev gitleaks "${args[@]}"
HOOK
chmod +x "$hooks_dir/pre-commit"
echo "post-create: done"
