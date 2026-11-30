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

Install infra/stage/wal_host.py as the root-owned mode 0644 file /usr/local/libexec/crm-stage-wal-host.py. It verifies the Compose project and service and uses the inspected container ID for execution. Install the three units from infra/stage/systemd only after the initial backup passes. Run systemctl daemon-reload and enable --now the crm-wal-backup.timer and crm-wal-check.timer units. These schedule a daily full backup and a five-minute active check respectively. The check switches WAL and verifies delivery. Route nonzero exits to the stage operator with the emitted reason and correlation ID. Monitor available disk space, age of the last successful full backup, failed archive attempts since the last success, and pending .ready files in pg_wal/archive_status. Treat unknown monitoring state as a failure. Verify the alert reaches the operator before declaring the schedule monitored. A successful check measures the archive path at that instant. Record WAL lag and recovery time from actual observations.

If validation fails, preserve both the data volume and repository. Recreate only crm-db using the previously recorded stage image and original overlays to revert the server settings. Verify API and DB readiness. Record the archive discontinuity and begin a new baseline before relying on recovery again.

## Isolated restore

Restore into a newly created empty volume with the same PostgreSQL major version, pgBackRest config and key. Use a network isolated from CRM, its providers and application clients, with outbound TLS access to the backup repository. Choose a target from independently verified evidence. Run pgBackRest restore with that target, then boot with archiving disabled and no publicly exposed database listener. Confirm the target was reached and verify application facts written after the base backup. Missing or ambiguous WAL, an unavailable repository, or a key mismatch leaves recovery incomplete. Never apply a drill restore to the live volume.

The production recovery barrier and independent monotonic history described in [Receiver trust](13-RECEIVER-TRUST.md) still require separate proof. WAL does not establish acknowledged tenant, approval or revocation history, durable replay reservations, or coordinated Vault recovery. Keep authorization and activation closed.

### Reconstructing the demo project

The demo stack metadata under .local/stack/crm-demo.stack.json identifies the checkout, project, absolute state directory and API/IdP ports. Use the four pinned image references from infra/compose/images.lock.env, the owner UID/GID of the state directory, the existing CI owner label and the stage cursor key from its protected file. Pass secret material through the child process environment in memory. Keep shell tracing disabled and never print the rendered project. In the recorded deployment the checkout is /opt/crm-demo/source, the project is crm-demo, the UID/GID are 1000/1000, and ports are 5080/8080.

Before a database-only change, use the running crm-db container's working-directory and config-file labels. Render docker compose config --hash crm-db and require equality with its com.docker.compose.config-hash label. Compare the effective storage volume, secret bind sources and modes, TLS command, image ID/entrypoint, database environment, private network and published ports with docker inspect. Use structured in-memory comparisons and print only comparison results. Render the candidate with the WAL overlay last. Expect changes only to build, image, pull_policy, command and volumes. Confirm the original PostgreSQL TLS command prefix, the one additional read-only config mount and the existing named database volume. Check that the tested image's layer list extends the live image's layer list. Other stage services may have been deployed using different combinations of overlays or later configuration updates. Keep the operation scoped to crm-db.

After a reviewed rollout, archive an approved harmless live marker and recover it on a separate volume before claiming continuous coverage. A stopped local timer or lost VPS cannot deliver a local error notification. Configure independent off-host heartbeat monitoring, including an alert when no expected check arrives, monitor WAL backlog and disk headroom and verify actual operator delivery.

### Demo VPS deployment and rollback

The reviewed stage WAL overlay and its private pgBackRest configuration are installed below /opt/crm-demo/backup. Only root can traverse that directory. The config file is mode 0600 for the database container UID. The generated repository encryption key is retained separately on the operator host. Use the PostgreSQL-specific CA at /opt/crm-demo/postgres-ca/ca.pem when checking the live crm-db hostname.

For rollback of the original archive-mode deployment, the root-owned /opt/crm-demo/backup/stage-wal-rollout.py helper reconstructs the stage environment from protected files and compares the original service hash recorded for this rollout. Its rollback operation recreates only crm-db from the two preceding overlays and checks database/API readiness and the previous service hash. If the baseline changes, re-establish equivalence first. Disable the backup/check timers and wait for any running operations to finish before intentional rollback. Keep the repository, keys and original named volume. Reverting archive_mode interrupts continuous recovery coverage. Check peer TLS, then establish a fresh recovery baseline before asserting coverage again.

On 2026-11-30 the demo made its first live full backup in 279 seconds. A new isolated volume replayed the encrypted R2 backup and WAL to a named restore point between two live marker commits. The target promoted with the first marker present and the second absent; the live source still had both before cleanup. Marker creation through validation took 58 seconds. The API returned HTTP 200 after the drill. The check and backup timers were enabled; the systemd archive check succeeded with seven segments archived and zero archive failures observed. These are observations from one drill. Off-host alert delivery, missing-heartbeat detection, sustained backlog and disk monitoring, independent key escrow, security-history reconciliation, replay reservations and coordinated provider recovery remain open.

[Independent monitoring setup](17-STAGE-WAL-MONITOR.md) describes the prepared off-VPS Worker, signed heartbeat and separate channel switches. External deployment and confirmed alert delivery are pending.

The live database now runs crm-demo-postgres-backup:2.60.1-67a1377. The image adds the reviewed writer to the previously tested archive image. Archive push, repository initialization, checks, full backup and metadata inspection use the same fixed configuration. The new writer archived a fresh named restore point. An isolated reader downloaded its exact WAL segment from the pinned R2 repository and verified the named record using pg_waldump. The live readiness probe returned HTTP 200. No application rows were changed.

For a writer-only rollback, first wait for any active backup job to complete. Run the root-owned /opt/crm-demo/backup/writer-67a1377-rollout.py with the rollback argument. It recreates only crm-db from the preserved crm-demo-postgres-backup:2.60.1 image and validates the previous archiving service hash, database/API readiness, TLS and archive access. The repository, archiving configuration and named data volume remain in use. The separate stage-wal-rollout.py rollback disables archiving and belongs to the original archive-mode rollback procedure. A disposable PostgreSQL volume retained its marker when switching from the pinned writer image to the older archive image during rehearsal.
