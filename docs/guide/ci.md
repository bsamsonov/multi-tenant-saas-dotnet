# Continuous integration

`.github/workflows/ci.yml` runs on every push to `main`, every pull request and on demand:

- **dotnet:** `dotnet restore --locked-mode` (each project has a `packages.lock.json`), Release build with warnings as
  errors, all tests; the integration tests start PostgreSQL, Redis and Keycloak with Testcontainers. TRX results are an artifact.
- **shell:** `npm ci`, typecheck, Vitest, production build; `web/shell/dist` is an artifact.
- **medusa:** `npm ci --ignore-scripts` on `apps/medusa`, to keep its lock file installable, then the Medusa Enterprise
  package check and its tests (`apps/medusa/license-check`).
- **security:** a Trivy filesystem scan (settings in `trivy.yaml`). The job fails on a CRITICAL vulnerability that has a fix
  and on any secret. Other severities and misconfigurations are reported only. The `security-reports` artifact holds the
  full report (`trivy-report.txt`, `trivy-report.sarif`), the CycloneDX SBOM (`sbom.cdx.json`) and the license report
  (`licenses.txt`, `licenses.json`; informational).

Every action is pinned to a full commit SHA, and Trivy runs as the official image pinned by digest: in March 2026 the
version tags of the Trivy actions were force-pushed to malicious commits, and a tag can move, a SHA or a digest cannot.
Only first-party actions are used. Dependabot (`.github/dependabot.yml`) proposes weekly updates for the actions
and npm (majors of the Medusa app excluded). NuGet versions are raised by hand with `dotnet restore --force-evaluate`, because
Dependabot leaves the lock files of transitive projects behind; the Trivy image in `TRIVY_IMAGE` is bumped by hand (its vulnerability database is fresh on every run).
The scan includes npm devDependencies, because they build the shell bundle. The license report covers npm packages;
NuGet lock files carry no license data, so .NET licenses are tracked in [docs/oss-license-register.md](../oss-license-register.md). To run the scan locally:
`docker run --rm -v "$PWD:/src:ro" -v "$HOME/.cache/trivy:/root/.cache/trivy" -w /src <TRIVY_IMAGE from ci.yml> fs --config trivy.yaml /src`.
