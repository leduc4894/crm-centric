# Wave 2.5 default organization contract

The user requested the [Wave 2.5 plan](../superpowers/plans/2026-12-01-wave-2-5-default-organization.md) on branch `wave-2.5` using SDD. Task 1 defines the authenticated GET operation and configuration parser. Task 2 owns the running endpoint. See the [design](../superpowers/specs/2026-12-01-wave-2-5-default-organization-design.md) and [configuration runbook](../operations/12-DEFAULT-ORGANIZATION.md).

Commit `9b1d338` contains the CRM OpenAPI change, generated CRM TypeScript and .NET SDKs, parser, contract and parser tests and runbook. The existing branch-creation handoff is an untracked user file. No deployment or real tenant provisioning occurred.

- `python3 -m unittest discover -s tests/Contract -p 'test_default_organization.py' -v` failed on the missing operation, then passed 1/1.
- `dotnet test tests/Integration/Integration.csproj --filter 'FullyQualifiedName~DefaultOrganizationTests'` failed compilation on the missing parser, then passed 9/9, zero skips using SDK 10.0.403.
- `python3 scripts/contracts/generate.py` and `python3 scripts/contracts/check.py` passed with the pinned toolchain.
- `python3 scripts/contracts/compatibility.py --base-ref origin/main --mvp-reviewed-policy` failed with SECURITY_REVIEW_REQUIRED, correlation 6a9def9f-5aa8-4ffa-8725-c2176850a7b9, before semantic evaluation. The new operation is membership-based and specifies no extra token scope. The project checks for a nonempty scope list on new CRM operations. Maintainer review is pending. No breaking or compatible verdict was reached.
- `bash tests/ClientConsumers/run.sh` initially failed NU1403 after TypeScript and historical .NET checks. The unpublished v2 package content changed.
- Full local suite, hosted CI and acceptance drills did not run. Security and P0 remain open.

Next steps are scoped SDD review, resolution of the security-review gate, and the runtime lookup and PostgreSQL tests in Task 2.

Updated only the two v2 consumer fixture locks from the normalized candidate package. The fresh locked rerun is in progress, with TypeScript wire checks passed. See /tmp/w25-consumer-final.log for the final result.

The original consumer rerun passed PACKAGED_CONSUMERS_OK. Subsequent review found a source break for consumers implementing the previous IApiDefaultClient. A compile fixture in tests/ClientConsumers/dotnet-v2 reproduced CS0535 on the new abstract member. The OpenAPI Organization tag now directs Corvus to generate IApiOrganizationClient and ApiOrganizationClient. Both default client source files match ff6956d. The fixture built with zero errors, and the final packaged run passed PACKAGED_CONSUMERS_OK after refreshing the two candidate v2 lock hashes. The focused contract test and generated freshness check passed. The isolated TypeScript and compiled .NET CRM public-surface comparisons against ff6956d both returned compatible. Actual-base security review remains required, correlation 9c7a702d-c408-4847-8382-9be9ca999e6f. No semantic verdict exists from that gate.
