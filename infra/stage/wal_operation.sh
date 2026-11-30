#!/bin/sh
# Run as the database OS user; pgBackRest and its config have fixed locations.
set -eu
IFS= read -r correlation < /proc/sys/kernel/random/uuid
if [ "$#" -gt 1 ] && { [ "$1" != archive-push ] || [ "$#" -ne 2 ]; }; then
    echo "WAL_OPERATION_ARGUMENT_INVALID correlation=$correlation" >&2
    exit 2
fi
operation=${1:-}
case "$operation" in
    archive-push)
        case "${2:-}" in
            pg_wal/*) ;;
            *) echo "WAL_ARCHIVE_ARGUMENT_INVALID correlation=$correlation" >&2; exit 2 ;;
        esac
        set -- archive-push "$2"
        limit=90 ;;
    check|stanza-create) limit=180 ;;
    backup) set -- backup --type=full; limit=3600 ;;
    info) set -- --repo=1 --output=json info; limit=45 ;;
    *) echo "WAL_OPERATION_INVALID correlation=$correlation" >&2; exit 2 ;;
esac
# /proc/self/fd contains numeric entries only, so no supplemental *.conf is read.
set -- /usr/bin/timeout -k 5 "$limit" /usr/bin/env -i PATH=/usr/bin:/bin /usr/bin/pgbackrest \
    --config=/etc/pgbackrest/pgbackrest.conf --config-include-path=/proc/self/fd --stanza=crm "$@"
if [ "$operation" = info ]; then
    # The heartbeat producer consumes the JSON privately.
    if "$@" 2>/dev/null; then exit 0; fi
elif "$@" >/dev/null 2>&1; then
    exit 0
fi
echo "WAL_OPERATION_FAILED operation=$operation correlation=$correlation" >&2
exit 1
