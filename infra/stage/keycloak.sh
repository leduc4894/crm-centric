#!/usr/bin/env bash
set -euo pipefail
fail() {
    local correlation
    IFS= read -r correlation < /proc/sys/kernel/random/uuid
    printf '{"service":"keycloak","eventName":"configuration_failed","reasonToken":"STAGE_CONFIGURATION_INVALID","correlationId":"%s"}\n' "${correlation//-/}" >&2
    exit 1
}
[[ $(id -u) != 0 && ${KC_HOSTNAME:-} == https://authdemo.ducinvest.com && ${KC_DB_USERNAME:-} == keycloak ]] || fail
[[ $# == 3 && $1 == start && $2 == --optimized && $3 == --import-realm ]] || fail
[[ -z ${KC_DB_PASSWORD:-} && -z ${KC_BOOTSTRAP_ADMIN_PASSWORD:-} ]] || fail
read_secret() {
    local file=$1
    [[ -f "$file" && ! -L "$file" && -r "$file" && -s "$file" ]] || return 1
    [[ $(stat -c %a -- "$file" 2>/dev/null) == 600 && $(stat -c %u -- "$file" 2>/dev/null) == $(id -u) ]] || return 1
    cat -- "$file" 2>/dev/null
}
if ! KC_DB_PASSWORD=$(read_secret /run/secrets/idp_db_password); then fail; fi
if ! KC_BOOTSTRAP_ADMIN_PASSWORD=$(read_secret /run/secrets/idp_admin_password); then fail; fi
[[ -n "$KC_DB_PASSWORD" && -n "$KC_BOOTSTRAP_ADMIN_PASSWORD" ]] || fail
export KC_DB_PASSWORD KC_BOOTSTRAP_ADMIN_PASSWORD
exec /opt/keycloak/bin/kc.sh "$@"
