ARG GO_VERSION=1.27.5
ARG DOTNET_SDK=8.0.428
FROM golang:${GO_VERSION}-bookworm AS go
FROM mcr.microsoft.com/dotnet/sdk:${DOTNET_SDK}-bookworm-slim AS dotnet
FROM python:3.13-bookworm
RUN apt-get update && apt-get install -y --no-install-recommends libicu72 \
    && rm -rf /var/lib/apt/lists/*
COPY --from=go /usr/local/go /usr/local/go
COPY --from=dotnet /usr/share/dotnet /usr/share/dotnet
ENV PATH="/usr/local/go/bin:/usr/share/dotnet:${PATH}"
WORKDIR /work
COPY benchmarks/ benchmarks/
ENTRYPOINT ["python", "benchmarks/run.py"]
