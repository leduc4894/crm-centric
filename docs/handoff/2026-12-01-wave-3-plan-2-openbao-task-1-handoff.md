## Task 1 — real TLS OpenBao fixture

Implemented on wave-3 at ceaba3d. Changes cover infra/compose/images.lock.env, infra/openbao/openbao.hcl, tests/Integration/Fixtures/OpenBaoFixture.cs and tests/Integration/OpenBaoServerTests.cs.

The [latest official release](https://api.github.com/repos/openbao/openbao/releases/latest) returned v2.7.3. The [support policy](https://openbao.org/community/policies/support/) covers the latest release on a best-effort basis. The [publisher installation instructions](https://openbao.org/docs/install/) identify quay.io/openbao/openbao. The command `docker buildx imagetools inspect quay.io/openbao/openbao:2.7.3` returned OCI index sha256:ba4b133eb9586630024e71a617e66f37f29cc3534cdd46a6233e098ceded8dc9 with linux/amd64 and linux/arm64 among its platforms. Pull by tag and index digest succeeded.

RED and GREEN used `.local/ci-dotnet/dotnet test tests/Integration --no-restore --filter FullyQualifiedName~OpenBaoServerTests`. RED reported CS0246 for the absent OpenBaoFixture. GREEN passed 1/1 using real Docker. Three pre-existing CA1416 warnings reference ImageEvidenceSecretTests. Test covers untrusted TLS failure, init, sealed read failure, threshold unseal, KV v2 mount/write/read, snapshot retrieval and reseal. The ephemeral fixture uses a private host tmpfs directory for TLS, a container tmpfs for Raft, and runtime-generated shares and operator token. Post-run checks found no fixture container or TLS directory. No package dependency changes.

The HCL currently targets one node and the fixture's TLS and Raft paths. Subsequent tasks own persistent deployment, AppRole, restart and restore verification. No dependency or Semgrep gate rerun. Deferred failures and broader acceptance remain open.

User authorized Plan 2 SDD on wave-3. The fixture task follows [the design](../superpowers/specs/2026-12-01-wave-3-plan-2-openbao-design.md). Implementation committed. No blockers in this task. Next review the fixture against Task 1 and continue the plan in order.

### Image license and vulnerability review, 2026-12-01

The tagged OpenBao source declares MPL-2.0 (license blob f4f97ee5853a2b2ba9121ea21589c706edf7a1cc). Docker inspection of the pulled amd64 image at the pinned index returned the same OCI license label. Bundled dependencies retain their own licenses. [Release license](https://github.com/openbao/openbao/blob/v2.7.3/LICENSE)

Checked the release after the original pin. `docker buildx imagetools inspect --raw quay.io/openbao/openbao:2.7.3` enumerated the Linux child manifests in the index recorded above. For each child, queried Quay’s manifest security API with `vulnerabilities=true`. All six returned status `scanned`. Each reported 2 high, 6 medium and 14 unknown-severity package/advisory matches across amd64, arm64, arm/v6, ppc64le, riscv64 and s390x. The amd64 child is sha256:b9418c63e2185157d8ee8689a8a93265d5aadad677d6320156172bd42ad3b10b. [Quay scan for the tested image](https://quay.io/api/v1/repository/openbao/openbao/manifest/sha256:b9418c63e2185157d8ee8689a8a93265d5aadad677d6320156172bd42ad3b10b/security?vulnerabilities=true)

Both high matches on amd64 concern RSA JWK parsing denial of service, affecting go-jose v4.1.4 and v3.0.5. Quay identifies v4.1.6 as a fix for v4 and gives no fixed v3 version. Additional findings include Alpine libcrypto3/libssl3 3.5.9-r0 with 3.5.9-r1 listed as fixed. Deployment risk remains open pending an upstream fixed image and rescan or an explicit risk disposition. The current pin was exercised only in the isolated test fixture. No deployment approval was requested or granted. The repository dependency/Semgrep deferral does not dispose of these image findings. [Upstream Go JOSE advisory](https://github.com/advisories/GHSA-mgcc-cww5-fp2q)

This evidence-only review used the tagged GitHub license endpoint, local Docker image inspection, Quay scans, and the GitHub advisory endpoint. Runtime tests were not rerun for the documentation change.
