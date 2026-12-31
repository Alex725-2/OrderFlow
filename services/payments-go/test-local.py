import os
import socket
import subprocess
import tempfile
import time
import uuid
from pathlib import Path

SERVICE = Path(__file__).resolve().parent
TOOLS = Path(os.environ.get("ORDERFLOW_TOOLS", "C:/Tools/OrderFlow.Go"))
PG = Path(os.environ.get("ORDERFLOW_PG_BIN", "C:/Program Files/PostgreSQL/15/bin"))
RABBIT = TOOLS / "rabbit/rabbitmq_server-4.1.8/sbin"
PG_PORT, AMQP_PORT, EPMD_PORT, DIST_PORT = 55439, 5678, 43679, 25678


def available(port):
    with socket.socket() as sock:
        sock.settimeout(0.5)
        return sock.connect_ex(("127.0.0.1", port)) != 0


def run(args, env, *, script=None, check=True, quiet=False):
    return subprocess.run(
        [str(arg) for arg in args], cwd=SERVICE, env=env, input=script, text=True,
        check=check, timeout=180, capture_output=quiet,
    )


def main(suite=None):
    if not all(map(available, [PG_PORT, AMQP_PORT, EPMD_PORT, DIST_PORT])):
        raise RuntimeError("An isolated test port is already in use")
    runs = TOOLS / "runs"
    runs.mkdir(exist_ok=True)
    root = Path(tempfile.mkdtemp(prefix="payments-", dir=runs))
    # PostgreSQL lowers privileges on Windows. The restricted token still has
    # the current user's SID, but cannot use the Administrators ACE.
    account = subprocess.check_output(["whoami"], text=True).strip()
    subprocess.run(["icacls", str(root), "/grant", f"{account}:(OI)(CI)M"],
                   check=True, capture_output=True, timeout=15)
    print(f"Evidence directory: {root}", flush=True)
    pgdata = root / "pg"
    bootstrap_password, migrator_password, app_password, amqp_password, cookie = (
        uuid.uuid4().hex for _ in range(5)
    )
    pwfile = root / "initdb.txt"
    pwfile.write_text(bootstrap_password + "\n", encoding="ascii")
    env = {
        **os.environ,
        "GOPATH": str(TOOLS / "gopath"),
        "GOCACHE": str(TOOLS / "go-cache"),
        "GOTOOLCHAIN": "local",
        "PGPASSWORD": bootstrap_password,
        "ERLANG_HOME": str(TOOLS / "erlang"),
        "ERL_EPMD_PORT": str(EPMD_PORT),
        "ERL_EPMD_ADDRESS": "127.0.0.1",
        "RABBITMQ_BASE": str(root / "rabbit"),
        "RABBITMQ_CONFIG_FILE": str(root / "rabbitmq.conf"),
        "RABBITMQ_NODENAME": "orderflow_spike@localhost",
        "RABBITMQ_DIST_PORT": str(DIST_PORT),
        "RABBITMQ_SERVER_ADDITIONAL_ERL_ARGS": f"-kernel inet_dist_use_interface {{127,0,0,1}} -setcookie {cookie}",
        "RABBITMQ_CTL_ERL_ARGS": f"-setcookie {cookie}",
        "ORDERFLOW_TEST_PG_CTL": str(PG / "pg_ctl.exe"),
        "ORDERFLOW_TEST_PG_DATA": str(pgdata),
        "ORDERFLOW_TEST_RABBIT_CTL": str(RABBIT / "rabbitmqctl.bat"),
        "ORDERFLOW_TEST_PG_PORT": str(PG_PORT),
        "ORDERFLOW_TEST_DB": f"postgres://orderflow_payments_app:{app_password}@127.0.0.1:{PG_PORT}/orderflow_payments?sslmode=disable",
        "PAYMENTS_MIGRATOR_URL": f"postgres://orderflow_payments_migrator:{migrator_password}@127.0.0.1:{PG_PORT}/orderflow_payments?sslmode=disable",
        "ORDERFLOW_TEST_AMQP": f"amqp://wire_spike:{amqp_password}@127.0.0.1:{AMQP_PORT}/orderflow_spike",
    }
    config = root / "rabbitmq.conf"
    config.write_text(
        f"listeners.tcp.1 = 127.0.0.1:{AMQP_PORT}\ndefault_user = wire_spike\n"
        f"default_pass = {amqp_password}\ndefault_vhost = orderflow_spike\n",
        encoding="ascii",
    )
    broker = None
    try:
        run([PG / "initdb.exe", "-D", pgdata, "-U", "orderflow_test_admin", "-A", "scram-sha-256",
             f"--pwfile={pwfile}", "--encoding=UTF8", "--no-locale"], env)
        pwfile.unlink()
        with (pgdata / "postgresql.conf").open("a", encoding="ascii") as stream:
            stream.write(f"\nlisten_addresses = '127.0.0.1'\nport = {PG_PORT}\nmax_connections = 20\n")
        run([PG / "pg_ctl.exe", "-D", pgdata, "-l", root / "postgres.log", "-w", "start"], env)
        psql = [PG / "psql.exe", "-X", "-h", "127.0.0.1", "-p", PG_PORT, "-U", "orderflow_test_admin",
                "-d", "postgres", "-v", "ON_ERROR_STOP=1"]
        run([*psql, "-f", SERVICE / "migrations/bootstrap.psql"], env)
        assignments = (f"ALTER ROLE orderflow_payments_app PASSWORD '{app_password}';\n"
                       f"ALTER ROLE orderflow_payments_migrator PASSWORD '{migrator_password}';\n")
        altered = run(psql, env, script=assignments, check=False, quiet=True)
        if altered.returncode:
            raise RuntimeError("Isolated role credentials could not be assigned")
        with (root / "rabbit.log").open("wb") as stream:
            broker = subprocess.Popen([str(RABBIT / "rabbitmq-server.bat")], env=env,
                                      stdout=stream, stderr=subprocess.STDOUT,
                                      creationflags=subprocess.CREATE_NEW_PROCESS_GROUP)
        deadline = time.monotonic() + 70
        while available(AMQP_PORT):
            if broker.poll() is not None or time.monotonic() >= deadline:
                raise RuntimeError("Isolated RabbitMQ failed to start, see rabbit.log")
            time.sleep(0.25)
        go = TOOLS / "go/bin/go.exe"
        run([go, "run", "./cmd/payments-migrate"], env)
        run([go, "run", "./cmd/payments-migrate"], env)
        binary = root / "payments-test.exe"
        run([go, "build", "-o", binary, "./cmd/payments"], env)
        env["ORDERFLOW_TEST_SERVICE_EXE"] = str(binary)
        if suite is None:
            run([go, "test", "-timeout=90s", "-count=1", "-v", "./..."], env)
        else:
            suite(root, env, psql)
    finally:
        try:
            if broker is not None and broker.poll() is None:
                run([RABBIT / "rabbitmqctl.bat", "stop"], env, check=False, quiet=True)
                broker.wait(timeout=20)
            epmd = next((TOOLS / "erlang").glob("erts-*/bin/epmd.exe"), None)
            if epmd is not None:
                run([epmd, "-port", EPMD_PORT, "-kill"], env, check=False, quiet=True)
        finally:
            try:
                if pgdata.is_dir():
                    run([PG / "pg_ctl.exe", "-D", pgdata, "-w", "-m", "fast", "stop"],
                        env, check=False, quiet=True)
            finally:
                config.unlink(missing_ok=True)
                pwfile.unlink(missing_ok=True)
    if not all(map(available, [PG_PORT, AMQP_PORT, EPMD_PORT, DIST_PORT])):
        raise RuntimeError("Isolated listeners remain after testing")


if __name__ == "__main__":
    main()
