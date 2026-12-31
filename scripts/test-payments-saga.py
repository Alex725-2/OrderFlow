import importlib.util
import os
import subprocess
import time
from contextlib import ExitStack
from pathlib import Path
from urllib.error import URLError
from urllib.parse import urlparse
from urllib.request import urlopen

ROOT = Path(__file__).resolve().parents[1]
spec = importlib.util.spec_from_file_location("payments_test_stand", ROOT / "services/payments-go/test-local.py")
stand = importlib.util.module_from_spec(spec)
spec.loader.exec_module(stand)


def browser_smoke(root, env):
    ports = (5173, 5180, 5281, 5282, 5291)
    if not all(stand.available(port) for port in ports):
        raise RuntimeError(f"Browser stand requires free loopback ports {ports}")
    browser_env = {
        **env,
        "ASPNETCORE_ENVIRONMENT": "Production",
        "ASPNETCORE_URLS": "http://localhost:5180",
        "RabbitMq__Host": env["TEST_RABBIT_HOST"],
        "RabbitMq__Port": env["TEST_RABBIT_PORT"],
        "RabbitMq__VirtualHost": env["TEST_RABBIT_VHOST"],
        "RabbitMq__Username": env["TEST_RABBIT_USER"],
        "RabbitMq__Password": env["TEST_RABBIT_PASSWORD"],
        "Diagnostics__ListenUrl": "http://127.0.0.1:5282",
        "Diagnostics__WorkerUrl": "http://127.0.0.1:5282",
        "Payments__GoEnabled": "true",
        "Payments__GrpcUrl": "http://127.0.0.1:5291",
        "Payments__HealthUrl": "http://127.0.0.1:5281",
        "PAYMENTS_DATABASE_URL": env["ORDERFLOW_TEST_DB"],
        "PAYMENTS_AMQP_URL": env["ORDERFLOW_TEST_AMQP"],
        "PAYMENTS_HTTP_ADDR": "127.0.0.1:5281",
        "PAYMENTS_GRPC_ADDR": "127.0.0.1:5291",
    }
    if redis := env.get("TEST_REDIS_CONNECTION"):
        browser_env.update(Redis__Enabled="true", Redis__ConnectionString=redis)

    subprocess.run(["dotnet", "build", "src/OrderFlow.Worker", "-c", "Release", "-p:NuGetAudit=false"],
                   env=browser_env, cwd=ROOT, timeout=120, check=True)

    def stop(process):
        if process.poll() is None:
            process.terminate()
            try:
                process.wait(timeout=10)
            except subprocess.TimeoutExpired:
                process.kill()
                process.wait(timeout=5)

    with ExitStack() as stack:
        def start(name, command, folder=ROOT):
            log = stack.enter_context((root / f"browser-{name}.log").open("wb"))
            process = subprocess.Popen(command, env=browser_env, cwd=folder, stdout=log, stderr=subprocess.STDOUT)
            stack.callback(stop, process)
            return process

        def ready(process, endpoint):
            deadline = time.monotonic() + 30
            while time.monotonic() < deadline and process.poll() is None:
                try:
                    with urlopen(endpoint, timeout=1) as response:
                        if response.status == 200:
                            return
                except (URLError, TimeoutError):
                    time.sleep(0.25)
            raise RuntimeError(f"Browser stand did not reach readiness at {endpoint}; see {root}")

        go = start("go", [env["ORDERFLOW_TEST_SERVICE_EXE"]])
        worker = start("worker", ["dotnet", "src/OrderFlow.Worker/bin/Release/net8.0/OrderFlow.Worker.dll"])
        api = start("api", ["dotnet", "src/OrderFlow.Api/bin/Release/net8.0/OrderFlow.Api.dll"])
        web = start("vite", ["node", "node_modules/vite/bin/vite.js", "--host", "127.0.0.1",
                            "--port", "5173", "--strictPort"], ROOT / "frontend")
        ready(go, "http://127.0.0.1:5281/health/ready")
        ready(worker, "http://127.0.0.1:5282/health/ready")
        ready(api, "http://127.0.0.1:5180/health/ready")
        ready(web, "http://127.0.0.1:5173/api/payments/capabilities")
        subprocess.run(["node", "frontend/scripts/smoke.mjs", "http://127.0.0.1:5173"],
                       env=browser_env, cwd=ROOT, timeout=180, check=True)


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
            if os.environ.get("ORDERFLOW_BROWSER_ONLY") == "1":
                browser_smoke(root, tests)
                return
            result = subprocess.run(test_args, env=tests, cwd=ROOT, timeout=360,
                                    stdout=stream, stderr=subprocess.STDOUT)
            if result.returncode == 0 and os.environ.get("ORDERFLOW_BROWSER_SMOKE") == "1":
                browser_smoke(root, tests)
    finally:
        if redis is not None and redis.poll() is None:
            redis.terminate()
            redis.wait(timeout=15)
    print(f".NET test exit: {result.returncode}. Evidence: {root / 'dotnet-tests.log'}", flush=True)
    if result.returncode:
        raise SystemExit(result.returncode)


if __name__ == "__main__":
    stand.main(suite)
