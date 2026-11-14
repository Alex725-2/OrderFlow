# Ubuntu 24.04 deployment runbook

These commands are instructions for a later deployment. They have not been run on the VPS. Keep all OrderFlow files in their own directory; never run these commands from the Investment Tracker directory.

## Prepare

1. Copy the repository to a dedicated directory such as `/opt/orderflow`.
2. Check available disk and memory (`df -h`, `free -m`, `docker stats --no-stream`). Builds need additional headroom. Do not stop or reconfigure existing services.
3. Create a private environment file:

```sh
cd /opt/orderflow
umask 077
cp .env.example .env
openssl rand -hex 32
openssl rand -hex 32
# Put one generated value in each password variable in .env, using your editor.
chmod 600 .env
```

Use independent hexadecimal values, avoiding connection-string delimiter problems. Never paste secrets into issues or commit them. Database/broker usernames are `orderflow`. Changing `.env` after initial volume creation does not rotate already-created database or broker users; rotate them explicitly in the services too.

## Build and start

```sh
docker compose config --quiet
docker compose build
docker compose up -d
docker compose ps -a
docker compose logs --tail=80 migrate api worker
curl --fail http://127.0.0.1:5080/health/ready
curl --fail http://127.0.0.1:5080/api/products
```

Migration exit code 0 is expected. Application startup is gated on that migration and broker health. The web health check calls API readiness. The API can still save orders during a broker outage; outbox delivery resumes later. Retention is a hosted service in the Worker and resumes when the Worker is up.

Review listening ports: OrderFlow should add only `127.0.0.1:5080`. Its Compose name is `orderflow`, and its volumes/networks are project-scoped. The broker has no management plugin. Never add public port mappings for PostgreSQL or RabbitMQ.

## Connect the existing Caddy

Only after local HTTP verification, choose a DNS hostname pointing to the VPS and add the independent site block from `deploy/Caddyfile.example` to the existing host Caddy configuration. Preserve every existing site block. Validate with your existing Caddy installation's `caddy validate --config ...` workflow, then reload using its existing service procedure. Do not replace the complete Caddyfile or launch another proxy on ports 80/443.

The example assumes Caddy runs on the host, as required for access to the host loopback address. If Caddy runs in a container, review the existing network arrangement before changing routing; do not expose OrderFlow publicly to work around it.

Visit the HTTPS hostname, create all four scenarios, inspect their timelines, and verify errors remain informative. Check that existing Investment Tracker URLs still work.

## Reliability smoke checks

```sh
# Worker outage: accepted orders stay queued and process on restart.
docker compose stop worker
# Create an order through the UI.
docker compose start worker

# Broker outage: the API still commits orders + outbox records.
docker compose stop rabbitmq
# Create an order through the UI. It should remain queued.
docker compose start rabbitmq
docker compose logs --tail=100 api worker
```

Run these only against your own isolated demo stack. Failed originals can be inspected with broker CLI via `docker compose exec rabbitmq rabbitmqctl list_queues name messages consumers`. There is intentionally no public broker administration or message replay endpoint. Do not replay terminal failures as a recovery strategy.

## Updates and recovery

Back up the database before schema changes:

```sh
docker compose exec -T postgres pg_dump -U orderflow orderflow > orderflow-backup.sql
docker compose build
docker compose up -d
docker compose ps -a
```

Do not add `-v` to `docker compose down`; it removes persistent data. Use `docker compose stop` to pause only this stack. A failed migration blocks dependent startup; inspect its logs and fix the schema/application compatibility before retrying. For future destructive migrations, plan a maintenance window and database rollback separately from image rollback.

Logs rotate at 3 × 10 MB per service. Keep database backups outside the public web directory with restrictive permissions. Monitor free disk; volumes and Docker image layers remain real storage costs. Avoid global Docker prune commands on a host shared with other applications.

Queue TTL/length limits and data expiry intentionally trade long-term delivery for bounded public-demo storage. During a very long outage, old demo messages can expire and old orders can be removed. No production order retention or financial durability claims are made.
