# syntax=docker/dockerfile:1
# CodeNinja e2e test image: .NET 11 SDK, rg 15.1.0, git, bash, python3, jq, codeninja installed from the locally
# packed tool, plus the fixture repository and the scenario harness.
#
# Build from the repository root (the tool package includes README.md and LICENSE):
#   docker build -f tests/e2e/Dockerfile -t codeninja-e2e .
# See tests/e2e/README.md for running scenarios.

ARG DOTNET_SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:11.0

# ---- pack: build the codeninja tool package from local source ------------------------------------------------
FROM ${DOTNET_SDK_IMAGE} AS pack
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1
WORKDIR /build
COPY README.md LICENSE ./
COPY src/ ./src/
# MSBuild also fetches the pinned inputs for the Razor and Swift grammars from GitHub.
RUN dotnet pack src/CodeNinja -c Release -o /nupkg

# ---- final: runtime prerequisites, tool, fixture and harness ---------------------------------------------------
FROM ${DOTNET_SDK_IMAGE}
ARG TARGETARCH
ARG RG_VERSION=15.1.0
ARG RG_SHA256_AMD64=1c9297be4a084eea7ecaedf93eb03d058d6faae29bbc57ecdaf5063921491599
ARG RG_SHA256_ARM64=2b661c6ef508e902f388e9098d9c4c5aca72c87b55922d94abdba830b4dc885e

RUN apt-get update \
    && apt-get install -y --no-install-recommends git bash python3 jq ca-certificates curl \
    && rm -rf /var/lib/apt/lists/*

# ripgrep: amd64 uses the static musl build, arm64 the gnu build (the only arm64 Linux asset); checksums pinned.
RUN set -eux; \
    arch="${TARGETARCH:-$(dpkg --print-architecture)}"; \
    case "$arch" in \
      amd64) target=x86_64-unknown-linux-musl; sha="$RG_SHA256_AMD64" ;; \
      arm64) target=aarch64-unknown-linux-gnu; sha="$RG_SHA256_ARM64" ;; \
      *) echo "unsupported architecture: $arch" >&2; exit 1 ;; \
    esac; \
    curl -fsSL -o /tmp/rg.tar.gz \
      "https://github.com/BurntSushi/ripgrep/releases/download/${RG_VERSION}/ripgrep-${RG_VERSION}-${target}.tar.gz"; \
    echo "${sha}  /tmp/rg.tar.gz" | sha256sum -c -; \
    tar -xzf /tmp/rg.tar.gz -C /tmp; \
    install -m 0755 "/tmp/ripgrep-${RG_VERSION}-${target}/rg" /usr/local/bin/rg; \
    rm -rf /tmp/rg.tar.gz "/tmp/ripgrep-${RG_VERSION}-${target}"; \
    rg --version

ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    NUGET_PACKAGES=/opt/nuget/packages

# codeninja comes only from the locally packed .nupkg: the NuGet config clears every other source, so a
# same-named package on nuget.org can never be picked up.
COPY --from=pack /nupkg/ /opt/codeninja/nupkg/
RUN set -eux; \
    printf '%s\n' \
      '<?xml version="1.0" encoding="utf-8"?>' \
      '<configuration>' \
      '  <packageSources>' \
      '    <clear />' \
      '    <add key="codeninja-local" value="/opt/codeninja/nupkg" />' \
      '  </packageSources>' \
      '</configuration>' > /opt/codeninja/nuget.config; \
    dotnet tool install codeninja --tool-path /opt/codeninja/bin --configfile /opt/codeninja/nuget.config

ENV PATH=/opt/codeninja/bin:${PATH} \
    CODENINJA_CMD=/opt/codeninja/bin/codeninja

COPY tests/e2e/fixture/ /opt/codeninja-e2e/fixture/
COPY tests/e2e/harness/ /opt/codeninja-e2e/harness/
COPY tests/e2e/README.md /opt/codeninja-e2e/README.md
WORKDIR /opt/codeninja-e2e

# The fixture builds and its tests pass (also warms the NuGet cache for later scenario runs).
RUN cp -r fixture /tmp/fixture-check \
    && dotnet test /tmp/fixture-check/TextStats.slnx \
    && rm -rf /tmp/fixture-check

RUN git --version && bash --version | head -n 1 && rg --version | head -n 1 && codeninja --version

# The REPL starts in a pty, passes the prerequisite check and exits cleanly.
RUN python3 harness/scenario.py smoke --out /tmp/e2e-smoke --settle 1 --turn-timeout 120 \
    && rm -rf /tmp/e2e-smoke
