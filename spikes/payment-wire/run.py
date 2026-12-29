import os
import re
import signal
import socket
import subprocess
import time
import uuid
from pathlib import Path
from tempfile import mkdtemp


ROOT = Path(os.environ.get("OF_SPIKE_TOOLS", "C:/Tools/OrderFlow.Go"))
SPIKE = Path(__file__).resolve().parent
RABBIT = ROOT / "rabbit/rabbitmq_server-4.1.8/sbin"
ERLANG = ROOT / "erlang"
PORT = 5678
EPMD = 43679
DIST = 25678


def wait_for(predicate, description, timeout=60):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if predicate():
            return
        time.sleep(0.25)
    raise RuntimeError(f"Timed out: {description}")


def port_open(port):
    try:
        with socket.create_connection(("127.0.0.1", port), timeout=0.2):
            return True
    except OSError:
        return False


def start(command, path, env):
    with path.open("wb") as stream:
        return subprocess.Popen(
            command, stdout=stream, stderr=subprocess.STDOUT, env=env, cwd=SPIKE,
            creationflags=subprocess.CREATE_NEW_PROCESS_GROUP,
        )


def terminate(process):
    if process.poll() is not None:
        return
    try:
        process.send_signal(signal.CTRL_BREAK_EVENT)
        process.wait(timeout=8)
    except (OSError, subprocess.TimeoutExpired):
        process.terminate()
        process.wait(timeout=8)


def main():
    if any(port_open(port) for port in (PORT, EPMD, DIST)):
        raise RuntimeError("One of the isolated RabbitMQ ports is already in use")

    broker_bin = RABBIT / "rabbitmq-server.bat"
    ctl_bin = RABBIT / "rabbitmqctl.bat"
    go_bin = ROOT / "bin/payment-wire-go.exe"
    dotnet_dll = SPIKE / "dotnet/bin/Release/net8.0/PaymentWire.dll"
    for path in (broker_bin, ctl_bin, ERLANG / "bin/erl.exe", go_bin, dotnet_dll):
        if not path.is_file():
            raise RuntimeError(f"Build or install missing prerequisite: {path}")

    run_root = ROOT / "runs"
    run_root.mkdir(exist_ok=True)
    run = Path(mkdtemp(prefix="wire-", dir=run_root))
    user, password, cookie = "wire_spike", uuid.uuid4().hex, uuid.uuid4().hex
    config = run / "rabbitmq.conf"
    config.write_text(
        f"listeners.tcp.1 = 127.0.0.1:{PORT}\n"
        f"default_user = {user}\ndefault_pass = {password}\n"
        "default_vhost = orderflow_spike\n"
        f"distribution.listener.port_range.min = {DIST}\n"
        f"distribution.listener.port_range.max = {DIST}\n",
        encoding="ascii",
    )
    env = {
        **os.environ,
        "ERLANG_HOME": str(ERLANG),
        "ERL_EPMD_PORT": str(EPMD),
        "ERL_EPMD_ADDRESS": "127.0.0.1",
        "RABBITMQ_BASE": str(run),
        "RABBITMQ_CONFIG_FILE": str(config),
        "RABBITMQ_NODENAME": "orderflow_spike@localhost",
        "RABBITMQ_DIST_PORT": str(DIST),
        "RABBITMQ_SERVER_ADDITIONAL_ERL_ARGS": f"-kernel inet_dist_use_interface {{127,0,0,1}} -setcookie {cookie}",
        "RABBITMQ_CTL_ERL_ARGS": f"-setcookie {cookie}",
        "OF_SPIKE_AMQP_URL": f"amqp://{user}:{password}@127.0.0.1:{PORT}/orderflow_spike",
    }

    def ctl(*args):
        result = subprocess.run([str(ctl_bin), *args], env=env, capture_output=True, timeout=40)
        if result.returncode:
            (run / ("ctl-" + args[0] + ".log")).write_bytes(result.stdout + result.stderr)
            raise RuntimeError(f"RabbitMQ control command failed: {args[0]}")
        return result.stdout.decode("utf-8", errors="replace")

    def dotnet(label, identifiers=None, scenario="normal"):
        ids = identifiers or {key: str(uuid.uuid4()) for key in ("PAYMENT", "ORDER", "MESSAGE", "CORRELATION")}
        child_env = {**env, **{f"OF_SPIKE_{key}_ID": value for key, value in ids.items()},
                     "OF_SPIKE_SCENARIO": scenario}
        output = run / f"{label}.log"
        with output.open("wb") as stream:
            result = subprocess.run(["dotnet", str(dotnet_dll)], env=child_env, stdout=stream,
                                    stderr=subprocess.STDOUT, timeout=55)
        match = re.search(r"event verified messageId=([0-9a-f-]+)", read(output))
        if result.returncode or match is None:
            raise RuntimeError(f".NET assertion failed: {label}; see {output.name}")
        print(f"{label}: event {match[1]} verified", flush=True)
        return match[1]

    print(f"Evidence directory: {run}", flush=True)
    broker = start([str(broker_bin)], run / "broker.log", env)
    consumer = None
    try:
        wait_for(lambda: port_open(PORT), "RabbitMQ loopback listener", timeout=90)
        consumer_log = run / "go.log"
        consumer = start([str(go_bin)], consumer_log, env)
        wait_for(lambda: "ready: command consumer" in read(consumer_log), "Go consumer")
        identifiers = {key: str(uuid.uuid4()) for key in ("PAYMENT", "ORDER", "MESSAGE", "CORRELATION")}
        event = dotnet("normal", identifiers)
        if dotnet("transport-duplicate", identifiers) != event:
            raise RuntimeError("Same MessageId created a different event")
        if dotnet("business-duplicate", {**identifiers, "MESSAGE": str(uuid.uuid4())}) != event:
            raise RuntimeError("Same PaymentId created a different event")
        dotnet("redelivery", scenario="redelivery")
        wait_for(lambda: "redelivered=true" in read(consumer_log), "actual broker redelivery")

        subprocess.run([str(go_bin), "-inject-invalid"], env=env, check=True, timeout=15)
        wait_for(lambda: "quarantine confirm=ack; nack requeue=false" in read(consumer_log), "quarantine")
        queues = ctl("list_queues", "-p", "orderflow_spike", "name", "messages_ready", "messages_unacknowledged")
        (run / "queues.log").write_text(queues, encoding="utf-8")
        if not re.search(r"(?m)^orderflow-spike-invalid\s+1\s+0\s*$", queues):
            raise RuntimeError("Expected one confirmed invalid message in quarantine")
        bindings = ctl("list_bindings", "-p", "orderflow_spike", "source_name", "destination_name", "routing_key")
        (run / "bindings.log").write_text(bindings, encoding="utf-8")
        for source, destination in (
            ("orderflow-spike-request-v1", "orderflow-spike-go"),
            ("orderflow-spike-result-v1", "orderflow-spike-dotnet"),
        ):
            if not re.search(rf"(?m)^{source}\t{destination}\t\s*$", bindings):
                raise RuntimeError(f"Expected binding: {source} -> {destination}")

        subprocess.run([str(go_bin), "-probe-return"], env=env, check=True, timeout=15)
        ctl("stop_app")
        wait_for(lambda: not port_open(PORT), "AMQP unavailable")
        wait_for(lambda: "broker unavailable or disconnected:" in read(consumer_log), "Go reconnect loop")
        ctl("start_app")
        wait_for(lambda: read(consumer_log).count("ready: command consumer") >= 2, "same Go process reconnected")
        dotnet("after-recovery")
        if read(consumer_log).count("duplicate=true") != 2:
            raise RuntimeError("Expected both duplicate paths to preserve a single logical result")
    finally:
        if consumer is not None:
            terminate(consumer)
        if broker.poll() is None:
            try:
                ctl("stop")
                broker.wait(timeout=20)
            except (RuntimeError, subprocess.TimeoutExpired):
                terminate(broker)
        epmd = next(ERLANG.glob("erts-*/bin/epmd.exe"), None)
        if epmd is not None:
            subprocess.run([str(epmd), "-port", str(EPMD), "-kill"], env=env,
                           capture_output=True, timeout=10)
        config.unlink(missing_ok=True)
    if any(port_open(port) for port in (PORT, EPMD, DIST)):
        raise RuntimeError("An isolated RabbitMQ listener remains after cleanup")
    print("PASS: MassTransit <-> Go live transport, duplicates, redelivery, quarantine and recovery", flush=True)


def read(path):
    if not path.exists():
        return ""
    return path.read_text(encoding="utf-8", errors="replace")


if __name__ == "__main__":
    main()
