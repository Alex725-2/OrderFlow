import argparse
import hashlib
import json
import math
import os
import platform
import shutil
import subprocess
import tempfile
from datetime import datetime, timezone
from pathlib import Path
from statistics import median


HERE = Path(__file__).resolve().parent
REPEATS = 25_000
WARMUP = 8_000
ROUNDS = 5
METRICS = ("throughput", "p50Us", "p95Us", "p99Us")


def execute(command, *, env=None, capture=False, timeout=180):
    return subprocess.run(
        [str(arg) for arg in command], cwd=HERE.parent, env=env, check=True,
        capture_output=capture, text=True, timeout=timeout,
    ).stdout


def main():
    parser = argparse.ArgumentParser(description="Сравнить обработку одного JSON-конверта в .NET и Go")
    parser.add_argument("--go", default="go")
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--output", type=Path, default=HERE / "results.json")
    args = parser.parse_args()
    fixture = HERE / "payment-envelope.json"
    started_at = datetime.now(timezone.utc).isoformat()
    os_cpu_count = os.cpu_count() or 1
    available_cpu_count = os.process_cpu_count() or 1
    concurrency = sorted({1, min(4, available_cpu_count)})
    samples = []

    with tempfile.TemporaryDirectory(prefix="orderflow-envelope-") as directory:
        work = Path(directory)
        project = work / "dotnet"
        shutil.copytree(HERE / "dotnet", project, ignore=shutil.ignore_patterns("bin", "obj"))
        dotnet_env = {
            **os.environ,
            "DOTNET_CLI_HOME": str(work),
            "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
            "DOTNET_GENERATE_ASPNET_CERTIFICATE": "false",
            "DOTNET_NOLOGO": "1",
            "DOTNET_PROCESSOR_COUNT": str(concurrency[-1]),
        }
        execute([args.dotnet, "build", project / "EnvelopeBench.csproj", "-c", "Release", "-o",
                 work / "output", "-p:NuGetAudit=false"], env=dotnet_env)
        go = work / ("envelope.exe" if os.name == "nt" else "envelope")
        go_env = {
            **os.environ, "GOTOOLCHAIN": "local", "GOENV": "off", "CGO_ENABLED": "0",
            "GOMAXPROCS": str(concurrency[-1]),
        }
        go_env.setdefault("GOCACHE", str(work / "go-cache"))
        counter = "counter_windows.go" if os.name == "nt" else "counter_unix.go"
        execute([args.go, "build", "-trimpath", "-o", go, HERE / "envelope.go", HERE / counter],
                env=go_env, timeout=300)
        implementations = (
            (".NET", [args.dotnet, work / "output" / "EnvelopeBench.dll"], dotnet_env),
            ("Go", [go], go_env),
        )
        for workers in concurrency:
            for index in range(ROUNDS):
                order = implementations if index % 2 == 0 else implementations[::-1]
                for stack, command, env in order:
                    data = json.loads(execute(
                        [*command, fixture, workers, REPEATS, WARMUP], env=env, capture=True, timeout=30
                    ))
                    values = (data[key] for key in METRICS)
                    if not all(math.isfinite(value) and value > 0 for value in values):
                        raise RuntimeError(f"Недостоверное измерение: {stack}, {workers}, {index + 1}")
                    samples.append({"stack": stack, "workers": workers, "run": index + 1, **data})

    report = {
        "startedAtUtc": started_at,
        "system": f"{platform.system()} {platform.release()} ({platform.version()}, {platform.machine()})",
        "processor": os.environ.get("PROCESSOR_IDENTIFIER") or platform.processor() or None,
        "logicalCpuCount": os_cpu_count,
        "availableCpuCount": available_cpu_count,
        "runtimeCpuCount": concurrency[-1],
        "timing": "QueryPerformanceCounter" if os.name == "nt" else "Monotonic high-resolution clocks",
        "fixtureSha256": hashlib.sha256(fixture.read_bytes()).hexdigest(),
        "operationsPerWorker": REPEATS,
        "warmupPerWorker": WARMUP,
        "runs": ROUNDS,
        "samples": samples,
    }
    args.output.write_text(json.dumps(report, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    print(f"Сохранено {len(samples)} замеров в {args.output}")
    print("Стек, исполнители, операций/с, p50 (мкс), p95 (мкс), p99 (мкс)")
    for workers in concurrency:
        for stack in (".NET", "Go"):
            group = [sample for sample in samples if sample["stack"] == stack and sample["workers"] == workers]
            values = [f"{median(sample[key] for sample in group):.2f}" for key in METRICS]
            print(", ".join([stack, str(workers), *values]))


if __name__ == "__main__":
    main()
