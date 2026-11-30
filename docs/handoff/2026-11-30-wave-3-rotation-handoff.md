# Wave 3 installation rotation

Task 5 on `wave-3`, starting at `7a18a1f`. The user authorized local Plan 2 work with the production gate closed. See the [remaining plan](../superpowers/plans/2026-11-30-wave-3-plan-2-con-lai.md), [callback contract](../contracts/MODULE-CALLBACKS.md), [webhook protocol](../contracts/WEBHOOK-PROTOCOL.md) and [updated lifecycle runbook](../operations/14-INSTALLATION-LIFECYCLE.md).

The schema and consumers were inspected. An approval supports one challenge generation, and an active binding writer checks the installation's single current generation. No webhook key consumer exists in src. A SQL overlap window alone cannot establish revocation or enforcement. No runtime code, migration, credential or grant was added. The shared worktree's prior plan, spec and handoff edits were left unstaged.

Next establish guarded activation and verified delivery. Then bind webhook key identity and revocation to the real ingress acceptance transaction and exercise exact expiry, wrong tenant, concurrent key change, compromise and recovery. Also verify outbound generation mapping at the real receiver gate. Rotation remains open. No CI, full suite, push or remote deployment was run.

Verification used the repository-local .NET SDK after the default shell returned command not found. `dotnet test tests/Integration/Integration.csproj -c Release --no-restore --filter 'DisplayName~cancel-vault-write|DisplayName~cancel-client-create'` passed both existing integration cases using PostgreSQL, Vault and Keycloak. These cases exercise cancellation during preparation. No overlap or positive rotation test was run. `git diff --check` passed for the runbook and handoff.

Review of 0a212fc clarified the production activation precondition in the runbook. Verify zero new protected effects at the independently deployed receiver for gate denial, unavailability and a credential from the wrong generation before committing active. Isolated two-generation tests can proceed. Documentation-only review, git diff --check passed, no test rerun.
