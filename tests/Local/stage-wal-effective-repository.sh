#!/usr/bin/env bash
# Run against a locally built PostgresBackup.Dockerfile image containing this checkout's writer.
set -euo pipefail
image=${1:?provide the locally built backup image}
folder=$(mktemp -d)
trap 'find "$folder" -depth -delete' EXIT
chmod 0755 "$folder"
mkdir "$folder/conf.d"
cat > "$folder/pgbackrest.conf" <<'CONFIG'
[global]
repo1-path=/tmp/crm-selected-repository
repo1-retention-full=2
start-fast=y
archive-timeout=30
log-level-file=off
log-level-console=off
[crm]
pg1-path=/var/lib/postgresql/18/docker
CONFIG
cat > "$folder/conf.d/wrong.conf" <<'CONFIG'
[global]
repo1-path=/tmp/crm-injected-includes
CONFIG
cid=$(docker run -d --rm --network none -v "$folder:/etc/pgbackrest:ro" \
    --entrypoint docker-entrypoint.sh -e POSTGRES_HOST_AUTH_METHOD=trust \
    -e PGDATA=/var/lib/postgresql/18/docker \
    -e PGBACKREST_REPO1_PATH=/tmp/crm-injected-environment \
    -e PGBACKREST_CONFIG_INCLUDE_PATH=/etc/pgbackrest/conf.d "$image" \
    postgres -c archive_mode=on -c 'archive_command=/usr/local/bin/pgbackrest-wal-operation archive-push "%p"')
trap 'docker stop "$cid" >/dev/null; find "$folder" -depth -delete' EXIT
for _ in {1..40}; do
    if docker exec "$cid" pg_isready -h 127.0.0.1 >/dev/null; then break; fi
    sleep 1
done
db() { docker exec -u postgres "$cid" "$@"; }
operation() { db /usr/local/bin/pgbackrest-wal-operation "$@"; }
db mkdir /tmp/crm-selected-repository /tmp/crm-injected-environment /tmp/crm-injected-includes
operation stanza-create
operation check
operation backup
operation info | python3 -c 'import json,sys; v=json.load(sys.stdin)[0]; assert v["status"]["code"]==0 and len(v["backup"])==1'
for path in /tmp/crm-injected-environment /tmp/crm-injected-includes; do
    contents=$(db ls -A "$path")
    if [[ -n "$contents" ]]; then echo "WAL_DRILL_REDIRECTED_REPOSITORY" >&2; exit 1; fi
done
db test -d /tmp/crm-selected-repository/backup/crm
db test -d /tmp/crm-selected-repository/archive/crm
# Archive completion may precede pg_stat_archiver's next stats flush.
for _ in {1..20}; do
    if [[ $(db psql -XqAt -c 'SELECT archived_count>0 AND last_archived_wal IS NOT NULL FROM pg_stat_archiver') == t ]]; then
        echo 'Archived WAL, full backup and metadata used the intended repository under both overrides.'
        exit 0
    fi
    sleep 1
done
echo 'WAL_DRILL_ARCHIVE_UNPROVEN' >&2
exit 1
