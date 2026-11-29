# Independent DemoModule receiver

This standalone ASP.NET service has no project or database reference to CRM. It provides the installation challenge and health endpoints for one configured installation. Action execution deliberately returns `503 INTEGRATION_AUTH_UNAVAILABLE`: the receiver-side OAuth validation, CRM authorization gate, contact ownership and durable action deduplication are not implemented. A successful challenge does not prove any of those controls or authorize activation.

Build with `dotnet build examples/demo-module/DemoModule.csproj -c Release`. Configure `DemoModule__ModuleId`, canonical `DemoModule__InstallationId`, lowercase `DemoModule__ManifestHash`, and `DemoModule__ChallengeKeyFile`. The file must be an absolute path to the exact 32 raw bytes provisioned for this installation and generation, with no group or other permissions. Transfer it over an authenticated operator-controlled channel; never put the key in the manifest, environment variables, logs or source control. Restart with updated trusted configuration for a new generation.

Production requests must use HTTPS. Configure the host's Kestrel certificate and endpoint through deployment-managed secret files. The `Testing` environment allows HTTP only from loopback for isolated tests; do not use it for deployment. The health response is exactly `{ "status": "ok" }`. The challenge endpoint validates the installation, manifest, source, nonce and expiry and returns the contract HMAC. CRM must still consume the challenge once under current trust and approval.

The local independent-process tests cover HTTPS, challenge verification by CRM, malformed requests and fail-closed actions. They do not establish a remotely deployed receiver, real gate enforcement, outage recovery or P0 acceptance.
