#!/bin/sh
set -eu
umask 077
correlation=$(cat /proc/sys/kernel/random/uuid)
reason=DEMO_DB_BOOTSTRAP_FAILED
booting=false
on_exit() {
    status=$?
    trap - EXIT INT TERM
    if [ "$booting" = true ]; then
        pg_ctl -D "$data" -m fast -w stop >/dev/null || status=1
    fi
    if [ "$status" -ne 0 ]; then echo "$reason $correlation" >&2; fi
    exit "$status"
}
trap on_exit EXIT
trap 'exit 1' INT TERM
root=/var/lib/postgresql
cluster=$root/demo-cluster
pending=$root/initializing-demo-cluster
socket=/tmp/bootstrap
mkdir -p "$socket" /tmp/db
case "$DEMO_INSTALLATION_ID" in
    *[!0-9a-f-]*|'') reason=DEMO_DB_INSTALLATION_INVALID; exit 1;;
esac
case "$DEMO_DB_VOLUME" in
    *[!a-zA-Z0-9_.-]*|'') reason=DEMO_DB_VOLUME_NAME_INVALID; exit 1;;
esac
witness=/run/provisioning
record=$witness/binding
system_id() {
    LC_ALL=C pg_controldata "$1" | awk -F: '/^Database system identifier:/ { gsub(/[[:space:]]/,"",$2); print $2 }'
}
# Existing volume and independent witness are supplied separately by the operator.
# The writable witness is available only to the one-time provisioning override.
# Lock the shared volume inode, independent of project name, PID namespace, or
# witness path. Keep fd 8 open across the final exec for the postmaster lifetime.
exec 8<"$root"
flock -nx 8 || { reason=DEMO_DB_VOLUME_BUSY; exit 1; }
exec 9<"$witness"
case "${1:-}" in
initialize)
    flock -nx 9 || { reason=DEMO_DB_PROVISIONING_BUSY; exit 1; }
    [ ! -e "$record" ] || { reason=DEMO_DB_ALREADY_RESERVED; exit 1; }
    witness_entry=$(find "$witness" -mindepth 1 -maxdepth 1 -print -quit) || { reason=DEMO_DB_WITNESS_INVALID; exit 1; }
    [ -z "$witness_entry" ] || { reason=DEMO_DB_WITNESS_INVALID; exit 1; }
    volume_entry=$(find "$root" -mindepth 1 -maxdepth 1 -print -quit) || { reason=DEMO_DB_VOLUME_UNRECOGNIZED; exit 1; }
    if [ -n "$volume_entry" ]; then
        reason=DEMO_DB_VOLUME_UNRECOGNIZED
        exit 1
    fi
    mkdir "$record"
    printf '%s\n' "$DEMO_INSTALLATION_ID" > "$record/installation"
    printf '%s\n' "$DEMO_DB_VOLUME" > "$record/volume-name"
    sync -f "$witness"
    mkdir "$pending"
    initdb -D "$pending" --username=postgres --auth-local=peer --auth-host=reject >/dev/null
    data=$pending
    ;;
serve)
    flock -ns 9 || { reason=DEMO_DB_PROVISIONING_BUSY; exit 1; }
    [ -f "$record/system-id" ] && [ -f "$record/installation" ] && [ -f "$record/volume-name" ] || { reason=DEMO_DB_WITNESS_REQUIRED; exit 1; }
    [ "$(cat "$record/installation")" = "$DEMO_INSTALLATION_ID" ] || { reason=DEMO_DB_INSTALLATION_MISMATCH; exit 1; }
    [ "$(cat "$record/volume-name")" = "$DEMO_DB_VOLUME" ] || { reason=DEMO_DB_VOLUME_MISMATCH; exit 1; }
    [ -s "$cluster/PG_VERSION" ] || { reason=DEMO_DB_CLUSTER_MISSING; exit 1; }
    expected=$(cat "$record/system-id")
    case "$expected" in ''|*[!0-9]*) reason=DEMO_DB_WITNESS_INVALID; exit 1;; esac
    [ "$(system_id "$cluster")" = "$expected" ] || { reason=DEMO_DB_CLUSTER_MISMATCH; exit 1; }
    data=$cluster
    ;;
*) reason=DEMO_DB_OPERATION_INVALID; exit 1;;
esac
pg_ctl -D "$data" -w -o "-c listen_addresses='' -c unix_socket_directories=$socket -c log_statement=none" -l /tmp/bootstrap.log start >/dev/null
booting=true
sql() { psql -X -q -v ON_ERROR_STOP=1 -h "$socket" -U postgres "$@"; }
if [ "$data" = "$pending" ]; then
    sql -d postgres <<'SQL'
CREATE ROLE demo_owner NOLOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
CREATE ROLE demo_runtime LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS;
CREATE DATABASE demo;
REVOKE ALL ON DATABASE demo FROM PUBLIC;
GRANT CREATE,CONNECT ON DATABASE demo TO demo_owner;
GRANT CONNECT ON DATABASE demo TO demo_runtime;
SQL
    sql -d demo -c 'SET ROLE demo_owner' -f /opt/schema.sql
    sql -d demo -v installation="$DEMO_INSTALLATION_ID" <<'SQL'
BEGIN;
REVOKE CREATE ON DATABASE demo FROM demo_owner;
REVOKE ALL ON SCHEMA public FROM PUBLIC;
SET LOCAL ROLE demo_owner;
INSERT INTO demo.installation(id) VALUES(:'installation'::uuid);
GRANT USAGE ON SCHEMA demo TO demo_runtime;
GRANT EXECUTE ON FUNCTION demo.apply_echo(uuid,uuid,text,text,text) TO demo_runtime;
COMMIT;
SQL
fi
binding=$(sql -At -d demo -v installation="$DEMO_INSTALLATION_ID" <<'SQL'
SELECT count(*) FROM demo.installation WHERE id::text=:'installation';
SQL
)
[ "$binding" = 1 ] || { reason=DEMO_DB_INSTALLATION_MISMATCH; exit 1; }
pg_ctl -D "$data" -m fast -w stop >/dev/null
booting=false
if [ "$data" = "$pending" ]; then
    mv -T "$pending" "$cluster"
    sync -f "$root"
    identifier=$(system_id "$cluster")
    case "$identifier" in ''|*[!0-9]*) reason=DEMO_DB_WITNESS_INVALID; exit 1;; esac
    printf '%s\n' "$identifier" > "$record/system-id.new"
    sync -f "$witness"
    mv "$record/system-id.new" "$record/system-id"
    sync -f "$witness"
    exit 0
fi
exec postgres -D "$cluster" -c listen_addresses='*' -c unix_socket_directories=/tmp/db \
    -c hba_file=/opt/deployment/pg_hba.conf -c ssl=on -c ssl_min_protocol_version=TLSv1.2 \
    -c ssl_cert_file=/run/db-tls/server.crt -c ssl_key_file=/run/db-tls/server.key \
    -c ssl_ca_file=/run/db-tls/client-ca.crt -c fsync=on -c full_page_writes=on \
    -c log_statement=none -c log_parameter_max_length=0 -c log_parameter_max_length_on_error=0 \
    -c log_min_error_statement=panic -c log_error_verbosity=terse
