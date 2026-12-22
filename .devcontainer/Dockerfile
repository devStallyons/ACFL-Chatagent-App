# Dev image (E01 §7.1). Base pinned by digest; tag kept for readability.
FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd

ARG GITLEAKS_VERSION=8.30.1
ARG GITLEAKS_SHA256_AMD64=551f6fc83ea457d62a0d98237cbad105af8d557003051f41f3e7ca7b3f2470eb
ARG GITLEAKS_SHA256_ARM64=e4a487ee7ccd7d3a7f7ec08657610aa3606637dab924210b3aee62570fb4b080
ARG OSV_SCANNER_VERSION=2.7.1
ARG OSV_SCANNER_SHA256_AMD64=fb7dab19a8bd9bbe5c3189f09d4b7ee1820c9553a23bac202648a56efd2f6ee8
ARG OSV_SCANNER_SHA256_ARM64=983d22fbad9724514e3fcc6acc83b5fa64c5ffa6b0d9f510028f22c1b223ff81
ARG TARGETARCH

SHELL ["/bin/bash", "-o", "pipefail", "-c"]

# OS tools, then sqlcmd (mssql-tools18) from the Microsoft Ubuntu repository.
RUN apt-get update \
 && apt-get install -y --no-install-recommends git jq curl openssl ca-certificates fonts-noto-core \
 && . /etc/os-release \
 && curl -fsSL https://packages.microsoft.com/keys/microsoft.asc -o /usr/share/keyrings/microsoft-prod.asc \
 && echo "deb [signed-by=/usr/share/keyrings/microsoft-prod.asc] https://packages.microsoft.com/ubuntu/${VERSION_ID}/prod ${VERSION_CODENAME} main" \
      > /etc/apt/sources.list.d/microsoft-prod.list \
 && apt-get update \
 && ACCEPT_EULA=Y apt-get install -y --no-install-recommends mssql-tools18 unixodbc \
 && rm -rf /var/lib/apt/lists/*

ENV PATH="${PATH}:/opt/mssql-tools18/bin"

# gitleaks and osv-scanner: pinned release binaries, SHA-256 from the projects'
# release checksum files (gitleaks_<v>_checksums.txt, osv-scanner_SHA256SUMS).
RUN case "${TARGETARCH:-amd64}" in \
      amd64) gl_arch=x64;   gl_sha="${GITLEAKS_SHA256_AMD64}"; osv_sha="${OSV_SCANNER_SHA256_AMD64}" ;; \
      arm64) gl_arch=arm64; gl_sha="${GITLEAKS_SHA256_ARM64}"; osv_sha="${OSV_SCANNER_SHA256_ARM64}" ;; \
      *) echo "unsupported architecture: ${TARGETARCH}" >&2; exit 1 ;; \
    esac \
 && cd /tmp \
 && curl -fsSLo gitleaks.tar.gz "https://github.com/gitleaks/gitleaks/releases/download/v${GITLEAKS_VERSION}/gitleaks_${GITLEAKS_VERSION}_linux_${gl_arch}.tar.gz" \
 && echo "${gl_sha}  gitleaks.tar.gz" | sha256sum -c - \
 && tar -xzf gitleaks.tar.gz -C /usr/local/bin gitleaks \
 && curl -fsSLo /usr/local/bin/osv-scanner "https://github.com/google/osv-scanner/releases/download/v${OSV_SCANNER_VERSION}/osv-scanner_linux_${TARGETARCH:-amd64}" \
 && echo "${osv_sha}  /usr/local/bin/osv-scanner" | sha256sum -c - \
 && chmod 0755 /usr/local/bin/gitleaks /usr/local/bin/osv-scanner \
 && rm -f gitleaks.tar.gz

# Headless Chromium for the pdf and chart tests (E09, DR-0064): installed by the driver of the Microsoft.Playwright
# package of Directory.Packages.props (keep PLAYWRIGHT_VERSION equal to it), with its libraries, readable by app.
ARG PLAYWRIGHT_VERSION=1.65.2
ENV PLAYWRIGHT_BROWSERS_PATH=/ms-playwright
RUN mkdir /tmp/playwright && cd /tmp/playwright \
 && dotnet new console --name PlaywrightInstall --output . >/dev/null \
 && dotnet add package Microsoft.Playwright --version "${PLAYWRIGHT_VERSION}" >/dev/null \
 && dotnet build -c Release -o out >/dev/null \
 && pwsh out/playwright.ps1 install --with-deps --only-shell chromium \
 && chmod -R a+rX /ms-playwright \
 && cd / && rm -rf /tmp/playwright /root/.nuget /root/.local/share/NuGet /var/lib/apt/lists/*

# The bind-mounted repo is owned by the host user, not "app": trust it for git
# (and for gitleaks, which runs git).
RUN git config --system --add safe.directory /workspace

# Folders for the named volumes, owned by the non-root user "app" (UID 1654)
RUN mkdir -p /home/app/.nuget/packages \
             /var/lib/colorfly/registry /var/lib/colorfly/keys /var/lib/colorfly/files \
 && chown -R app:app /home/app /var/lib/colorfly \
 && chmod 700 /var/lib/colorfly/registry /var/lib/colorfly/keys /var/lib/colorfly/files

USER app
