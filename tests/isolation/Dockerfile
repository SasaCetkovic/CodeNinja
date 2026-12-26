# Build only from a trusted CodeNinja checkout, never from the project being opened.
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS base
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

FROM base AS build
WORKDIR /build
COPY src/CodeNinja/CodeNinja.csproj src/CodeNinja/
RUN dotnet restore src/CodeNinja
COPY src/ src/
COPY README.md ./
RUN set -eu; case "$(dpkg --print-architecture)" in amd64) arch=x64 ;; arm64) arch=arm64 ;; *) exit 1 ;; esac; \
    dotnet publish src/CodeNinja --no-restore -c Release -r linux-$arch --no-self-contained -o /app

FROM base
RUN apt-get update && apt-get install -y --no-install-recommends git bash python3 curl ca-certificates \
    && rm -rf /var/lib/apt/lists/*
# Same ripgrep release and artifact checksums as tests/e2e/Dockerfile.
RUN set -eu; case "$(dpkg --print-architecture)" in \
    amd64) target=x86_64-unknown-linux-musl; sha=1c9297be4a084eea7ecaedf93eb03d058d6faae29bbc57ecdaf5063921491599 ;; \
    arm64) target=aarch64-unknown-linux-gnu; sha=2b661c6ef508e902f388e9098d9c4c5aca72c87b55922d94abdba830b4dc885e ;; \
    *) exit 1 ;; esac; \
    curl -fsSL -o /tmp/rg.tgz "https://github.com/BurntSushi/ripgrep/releases/download/15.1.0/ripgrep-15.1.0-${target}.tar.gz"; \
    echo "$sha  /tmp/rg.tgz" | sha256sum -c -; \
    tar -xzf /tmp/rg.tgz -C /tmp; \
    install -m 0755 "/tmp/ripgrep-15.1.0-${target}/rg" /usr/local/bin/rg; \
    rm -rf /tmp/rg.tgz "/tmp/ripgrep-15.1.0-${target}"; rg --version
COPY --from=build /app/ /opt/codeninja/
COPY tests/isolation/gateway.py /opt/codeninja/
WORKDIR /workspace
USER 1654:1654
ENTRYPOINT ["/usr/bin/python3", "-I", "-B", "/opt/codeninja/gateway.py"]
