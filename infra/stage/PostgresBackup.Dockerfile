ARG BASE_IMAGE
FROM ${BASE_IMAGE}
RUN apt-get -qq update \
 && apt-get -y --no-install-recommends install ca-certificates=20250419~deb12u2 pgbackrest=2.60.1-1.pgdg12+1 \
 && apt-get clean \
 && find /var/lib/apt/lists -mindepth 1 -delete
COPY --chmod=0555 wal_operation.sh /usr/local/bin/pgbackrest-wal-operation
