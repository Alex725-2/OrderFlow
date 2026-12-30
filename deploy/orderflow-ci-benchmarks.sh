#!/usr/bin/env bash
set -euo pipefail

output=$(realpath -m "${1:?pass an output directory}")
mkdir -p "$output"
image=orderflow-envelope-benchmark:local

git rev-parse HEAD > "$output/sha.txt"
{
  uname -a
  lscpu
  docker version
  docker compose version
} > "$output/environment.txt"

docker image inspect orderflow-api:local orderflow-payments-go:local \
  "$(docker compose images -q worker)" "$(docker compose images -q web)" \
  --format '{{json .RepoTags}} {{.Id}} {{.Os}}/{{.Architecture}} {{.Size}}' \
  > "$output/service-images.txt"

docker build -f benchmarks/Dockerfile -t "$image" .
docker image inspect "$image" --format '{{.Id}} {{.Os}}/{{.Architecture}}' >> "$output/environment.txt"
docker run --rm --entrypoint sh "$image" -c 'go version && dotnet --version && python --version' \
  >> "$output/environment.txt"
docker run --rm --network none --cpus=4 --memory=1g \
  --user "$(id -u):$(id -g)" -e HOME=/tmp -e DOTNET_CLI_HOME=/tmp \
  --mount "type=bind,source=$output,target=/results" \
  --entrypoint sh "$image" -ec '
    # .NET needs a private runtime directory when Docker supplies an unmapped UID.
    XDG_RUNTIME_DIR=$(mktemp -d)
    export XDG_RUNTIME_DIR
    exec python benchmarks/run.py --output /results/envelope-linux.json
  ' | tee "$output/envelope-summary.txt"
