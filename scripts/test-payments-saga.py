import importlib.util
import os
import subprocess
import time
from pathlib import Path
from urllib.parse import urlparse

ROOT = Path(__file__).resolve().parents[1]
spec = importlib.util.spec_from_file_location("payments_test_stand", ROOT / "services/payments-go/test-local.py")
stand = importlib.util.module_from_spec(spec)
spec.loader.exec_module(stand)


def suite(root, env, psql):
    stand.run(psql, env, script="CREATE DATABASE orderflow_saga_test;\n")
    broker = urlparse(env["ORDERFLOW_TEST_AMQP"])
    database = ("Host=127.0.0.1;Port=" + env["ORDERFLOW_TEST_PG_PORT"] +
                ";Database=orderflow_saga_test;Username=orderflow_test_admin;Password=" + env["PGPASSWORD"])
    tests = {
        **env,
        "TEST_DATABASE": database,
        "ConnectionStrings__Database": database,
        "TEST_RABBIT_HOST": "127.0.0.1",
        "TEST_RABBIT_PORT": str(broker.port),
        "TEST_RABBIT_VHOST": broker.path.lstrip("/"),
        "TEST_RABBIT_USER": broker.username,
        "TEST_RABBIT_PASSWORD": broker.password,
        "ORDERFLOW_INTEGRATION": "1",
        "ORDERFLOW_SAGA_INTEGRATION": "1",
        "DOTNET_GENERATE_ASPNET_CERTIFICATE": "false",
        "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
        "Logging__LogLevel__Microsoft.EntityFrameworkCore": "Warning",
    }
    test_args = ["dotnet", "test", "tests/OrderFlow.Tests/OrderFlow.Tests.csproj", "-c", "Release",
                 "-p:NuGetAudit=false", "--logger", "console;verbosity=normal"]
    if only := os.environ.get("ORDERFLOW_TEST_FILTER"):
        test_args.extend(("--filter", only))
    redis = None
    try:
        binaries = sorted((stand.TOOLS / "redis-7.4.8").rglob("redis-server.exe"))
        if binaries:
            if not stand.available(56379):
                raise RuntimeError("The isolated Redis port 56379 is already in use")
            with (root / "redis.log").open("wb") as log:
                redis = subprocess.Popen([str(binaries[0]), "--bind", "127.0.0.1", "--port", "56379",
                                          "--save", "", "--appendonly", "no"], cwd=root,
                                         stdout=log, stderr=subprocess.STDOUT)
            deadline = time.monotonic() + 15
            while stand.available(56379):
                if redis.poll() is not None or time.monotonic() >= deadline:
                    raise RuntimeError("Isolated Redis did not start, see redis.log")
                time.sleep(0.1)
            tests.update(ORDERFLOW_REDIS_INTEGRATION="1", TEST_REDIS_CONNECTION="127.0.0.1:56379")
        else:
            print("Isolated Redis binary absent; RedisIntegration tests will skip", flush=True)
        with (root / "dotnet-tests.log").open("wb") as stream:
            subprocess.run(["dotnet", "run", "--project", "src/OrderFlow.Api", "-c", "Release",
                            "--no-launch-profile", "-p:NuGetAudit=false", "--", "--migrate"],
                           env=tests, cwd=ROOT, timeout=180, check=True, stdout=stream, stderr=subprocess.STDOUT)
            result = subprocess.run(test_args, env=tests, cwd=ROOT, timeout=360,
                                    stdout=stream, stderr=subprocess.STDOUT)
    finally:
        if redis is not None and redis.poll() is None:
            redis.terminate()
            redis.wait(timeout=15)
    print(f".NET test exit: {result.returncode}. Evidence: {root / 'dotnet-tests.log'}", flush=True)
    if result.returncode:
        raise SystemExit(result.returncode)


if __name__ == "__main__":
    stand.main(suite)
