<!-- appsurface:unreleased-entry section="included" -->
### YAML and SSH dependency security updates

The [export CLI](../../Web/ForgeTrust.RazorWire.Cli/README.md#static-website-deployment-extras), [Docs](../../Web/ForgeTrust.AppSurface.Docs/README.md) and [Aspire integration](../../Aspire/ForgeTrust.AppSurface.Aspire/README.md#dependency-security) now require [YamlDotNet 18.1.2](https://github.com/YamlDotNet/YamlDotNet/releases/tag/v18.1.2) or later for CVE-2026-142212. Recursive YAML keys in a deployment manifest now produce a validation error instead of crashing the exporter.

The [Durable worker template](../../Durable/ForgeTrust.AppSurface.Durable.Templates/README.md#package-and-generated-project-contract) pins SSH.NET **2026.0.1** for its PostgreSQL tests. This release fixes [SCP path traversal (GHSA-h4g8-5qcx-7ccw)](https://github.com/sshnet/SSH.NET/security/advisories/GHSA-h4g8-5qcx-7ccw) and [SFTP memory exhaustion (GHSA-fpgr-j7rx-jw2p)](https://github.com/sshnet/SSH.NET/security/advisories/GHSA-fpgr-j7rx-jw2p). Existing workers should update the same entry in their own `Directory.Packages.props`.
