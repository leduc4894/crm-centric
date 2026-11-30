# Stage PostgreSQL physical backup and WAL

The optional stage overlay adds pgBackRest to the existing CRM PostgreSQL image. Enabling archive mode requires recreating the database container on its existing volume and briefly interrupts connections. PostgreSQL retains unarchived WAL while R2 is unreachable. Sustained failure can fill the host disk. The IdP database and Vault require separate recovery procedures.

## Prepare the repository

Use an independent R2 bucket and a dedicated repository prefix per cluster. Issue scoped credentials and store a separately generated 32-byte encryption key as 64 lowercase hexadecimal characters in an owner-only file. Keep an independently recoverable copy of this key and the repository coordinates outside the VPS and bucket. Loss of the key prevents restore. Verify ciphertext retrieval on an isolated host before relying on a backup. Three full backup sets are retained after successful expiration. A principal with delete access can remove history.

Set umask 077. On the operator machine, run the config generator in a private directory. It refuses to replace an existing output and requires owner-only input files.

```sh
python3 infra/stage/wal_config.py --env "$r2_file" --key "$key_file" \
  --prefix /crm-stage --output "$private_config"
```

Transfer the generated file over authenticated SSH by stdin into a root-controlled directory. Install with mode 0600 and ownership matching the PostgreSQL OS user. Remove temporary copies. Keep passwords, configuration contents and encryption material out of command arguments and logs.

## Change window

Record the running image ID, volume name, database size, free space, TLS settings and readiness. Take and retain a protected physical backup with matching server-major tools and verify the manifest using pg_verifybackup. Confirm the API health probe and a rollback window. Build the optional image from the actual stage database image, supplying only PostgresBackup.Dockerfile and wal_operation.sh as the build context. Set STAGE_WAL_BASE_IMAGE to the existing local database image and STAGE_WAL_IMAGE to a separate tag for the locally verified backup image and STAGE_WAL_CONFIG to the protected file. Use the existing project, environment and volume. Append infra/stage/wal-compose.yaml after the standard stage overlay. Recreate only crm-db with --no-build --no-deps. Check readiness, TLS and the API again.

As the PostgreSQL OS user inside the CRM database container run these commands in sequence.

```sh
/usr/local/bin/pgbackrest-wal-operation stanza-create
/usr/local/bin/pgbackrest-wal-operation check
/usr/local/bin/pgbackrest-wal-operation backup
```

Install the three units from infra/stage/systemd only after the initial backup passes. Run systemctl daemon-reload and enable --now the crm-wal-backup.timer and crm-wal-check.timer units. These schedule a daily full backup and a five-minute active check respectively. The check switches WAL and verifies delivery. Route nonzero exits to the stage operator with the emitted reason and correlation ID. Monitor available disk space, age of the last successful full backup, failed archive attempts since the last success, and pending .ready files in pg_wal/archive_status. Treat unknown monitoring state as a failure. Verify the alert reaches the operator before declaring the schedule monitored. A successful check measures the archive path at that instant. Record WAL lag and recovery time from actual observations.

If validation fails, preserve both the data volume and repository. Recreate only crm-db using the previously recorded stage image and original overlays to revert the server settings. Verify API and DB readiness. Record the archive discontinuity and begin a new baseline before relying on recovery again.

## Isolated restore

Restore into a newly created empty volume with the same PostgreSQL major version, pgBackRest config and key. Use a network isolated from CRM, its providers and application clients, with outbound TLS access to the backup repository. Choose a target from independently verified evidence. Run pgBackRest restore with that target, then boot with archiving disabled and no publicly exposed database listener. Confirm the target was reached and verify application facts written after the base backup. Missing or ambiguous WAL, an unavailable repository, or a key mismatch leaves recovery incomplete. Never apply a drill restore to the live volume.

The production recovery barrier and independent monotonic history described in [Receiver trust](13-RECEIVER-TRUST.md) still require separate proof. WAL does not establish acknowledged tenant, approval or revocation history, durable replay reservations, or coordinated Vault recovery. Keep authorization and activation closed.
