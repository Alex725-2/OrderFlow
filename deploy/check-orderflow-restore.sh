#!/usr/bin/env bash
set -euo pipefail

: "${RUNNER_TEMP:?Run on an isolated Linux CI runner}"
: "${COMPOSE_PROJECT_NAME:?Set the isolated Compose project}"
[[ "$COMPOSE_PROJECT_NAME" == payments-check-* ]]
umask 077
work=$(mktemp -d "$RUNNER_TEMP/orderflow-restore.XXXXXXXX")
restore_project="$COMPOSE_PROJECT_NAME-restore"

restore_compose() {
  docker compose -p "$restore_project" -f compose.yaml "$@"
}

trap 'restore_compose down --volumes' EXIT
restore_compose up --wait --wait-timeout 90 postgres

sed '/^\\connect orderflow_payments/,$d' services/payments-go/migrations/bootstrap.psql \
  | restore_compose exec -T postgres psql -X -U orderflow -d postgres -v ON_ERROR_STOP=1

snapshot() {
  local compose=$1 database=$2
  # Include every application table and a checksum of its rows, sorting by JSON text
  # so a different physical row order in the restored database cannot change the checksum.
  "$compose" exec -T postgres psql -XqAt -U orderflow -d "$database" -v ON_ERROR_STOP=1 <<'SQL'
SELECT format(
  'SELECT %L, count(*), md5(coalesce(string_agg(to_jsonb(row_data)::text, E''\n'' ORDER BY to_jsonb(row_data)::text), '''')) FROM %I.%I AS row_data;',
  schemaname || '.' || tablename, schemaname, tablename
)
FROM pg_tables
WHERE schemaname IN ('public', 'payments')
ORDER BY schemaname, tablename
\gexec
SELECT format('SELECT %L, last_value, is_called FROM %I.%I;',
  schemaname || '.' || sequencename, schemaname, sequencename)
FROM pg_sequences
WHERE schemaname IN ('public', 'payments')
ORDER BY schemaname, sequencename
\gexec
SQL
}

source_compose() {
  docker compose "$@"
}

for database in orderflow orderflow_payments; do
  dump="$work/$database.dump"
  source_compose exec -T postgres pg_dump -U orderflow -d "$database" -Fc > "$dump"
  source_compose exec -T postgres pg_restore -l < "$dump" > "$work/$database.toc"
  snapshot source_compose "$database" > "$work/$database.before"
  restore_compose exec -T postgres pg_restore -U orderflow -d "$database" --exit-on-error < "$dump"
  snapshot restore_compose "$database" > "$work/$database.after"
  diff -u "$work/$database.before" "$work/$database.after"
  echo "Verified restored data and migrations for $database"
done

grep -Eq '^public\.Orders\|[1-9][0-9]*\|' "$work/orderflow.after"
grep -Eq '^public\.PaymentAdmissionBudget\|[1-9][0-9]*\|t$' "$work/orderflow.after"
grep -Eq '^payments\.payment\|[1-9][0-9]*\|' "$work/orderflow_payments.after"
grep -Eq '^payments\.schema_migration\|[1-9][0-9]*\|' "$work/orderflow_payments.after"

privileges=$(restore_compose exec -T postgres psql -XqAt -U orderflow -d orderflow_payments -v ON_ERROR_STOP=1 <<'SQL'
SELECT has_schema_privilege('orderflow_payments_app', 'payments', 'USAGE')
   AND has_table_privilege('orderflow_payments_app', 'payments.payment', 'SELECT')
   AND NOT has_schema_privilege('orderflow_payments_app', 'payments', 'CREATE')
   AND NOT has_table_privilege('orderflow_payments_app', 'payments.schema_migration', 'TRUNCATE')
   AND pg_has_role('orderflow_payments_migrator', 'orderflow_payments_owner', 'MEMBER');
SQL
)
[[ "$privileges" == t ]]
echo 'Verified restored payment database privileges'
