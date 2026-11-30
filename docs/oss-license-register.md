# Open-source license register

Scope: every open-source application, container image and key library that OneBiz runs or builds on, with its license,
how we use it, and the risk for a **hosted SaaS offering** (we run the software for tenants; we do not ship it to them).
State as of **2026-11-30**. Each license was checked at its primary source: the project's LICENSE file in its repository
(at the release tag where the link shows one, otherwise on the default branch) or the vendor's license page.

This register covers direct dependencies and the transitive ones that carry a special license. The full transitive list
(NuGet, npm and the OS packages inside the container images) comes from CI: every build produces an SBOM and a license
report as build artifacts. Regenerate it from there instead of editing this file by hand.

Risk scale: **low** = permissive license, notice duty only; **medium** = a condition we must keep true, or a license that
is not open source; **high** = an obligation or fee we cannot meet as built.

## Applications and services

| Name | Version / tag | License (SPDX) | How used | Delivery | Risk | Source |
|---|---|---|---|---|---|---|
| Medusa (`@medusajs/*` core) | 2.23.1 | MIT | own image, extended with our plugin code (`apps/medusa/src`) | separate container per tenant, over HTTP | low: MIT, keep notice | [LICENSE@v2.23.1](https://github.com/medusajs/medusa/blob/v2.23.1/LICENSE) |
| Medusa Enterprise packages (`@medusajs/rbac`, `auth-oidc`, `audit`) | 2.23.1 | LicenseRef-Medusa-Enterprise (proprietary) | not installed: replaced by an empty MIT stub (`apps/medusa/stubs/medusa-enterprise`), guarded by a check in the image build and CI | none (the stub only throws if loaded) | low while the check holds, see finding 2 | [ENTERPRISE-LICENSE.md@v2.23.1](https://github.com/medusajs/medusa/blob/v2.23.1/ENTERPRISE-LICENSE.md) |
| Orchard Core | 3.0.1 | BSD-3-Clause | extended with our modules (`src/OneBiz.Website.*`), not a fork | in process (`OneBiz.Website`) | low: keep notice, no endorsement | [LICENSE@v3.0.1](https://github.com/OrchardCMS/OrchardCore/blob/v3.0.1/LICENSE) |
| Keycloak | `quay.io/keycloak/keycloak:26.8` | Apache-2.0 | as is (realm import, admin REST API) | separate container | low | [LICENSE.txt](https://github.com/keycloak/keycloak/blob/main/LICENSE.txt) |
| PostgreSQL | `docker.io/library/postgres:18.6` | PostgreSQL | as is | separate container | low | [postgresql.org/about/licence](https://www.postgresql.org/about/licence/) |
| Redis | `docker.io/library/redis:8.10` | RSALv2 OR SSPL-1.0 OR AGPL-3.0-only | as is, internal cache and session store | separate container, internal network only | medium: not open source under RSALv2/SSPL, see finding 1 | [LICENSE.txt](https://github.com/redis/redis/blob/unstable/LICENSE.txt), [redis.io/legal/licenses](https://redis.io/legal/licenses/) |
| RabbitMQ | `docker.io/library/rabbitmq:4.4-management` | MPL-2.0 | as is (broker + management plugin) | separate container | low: file-level copyleft only on modified files | [LICENSE](https://github.com/rabbitmq/rabbitmq-server/blob/main/LICENSE) |
| Mailpit | `docker.io/axllent/mailpit` | MIT | dev only | separate container | low: not part of production | [LICENSE](https://github.com/axllent/mailpit/blob/develop/LICENSE) |
| Node.js (base of the Medusa image) | `node:22.22-bookworm-slim` | MIT (Node.js) + Debian packages | base image of our own image | inside the Medusa container | low: OS packages (some GPL) are unmodified; duties apply only if the image is handed to third parties | [LICENSE](https://github.com/nodejs/node/blob/main/LICENSE) |
| .NET / ASP.NET Core runtime | 10 | MIT | as is | in process | low | [runtime](https://github.com/dotnet/runtime/blob/main/LICENSE.TXT), [aspnetcore](https://github.com/dotnet/aspnetcore/blob/main/LICENSE.txt) |
| .NET Aspire (AppHost, hosting packages) | 17.0.0 (`Aspire.Hosting.Keycloak` 17.0.0-preview.1.26567.5) | MIT | dev orchestration | AppHost process, dev only | low | [LICENSE.TXT](https://github.com/dotnet/aspire/blob/main/LICENSE.TXT) |
| CommunityToolkit.Aspire.Hosting.MailPit | 17.0.0 | MIT | dev orchestration | AppHost, dev only | low | [LICENSE](https://github.com/CommunityToolkit/Aspire/blob/main/LICENSE) |

## Libraries

| Name | Version | License (SPDX) | How used | Delivery | Risk | Source |
|---|---|---|---|---|---|---|
| YARP `Yarp.ReverseProxy` | 2.3.0 | MIT | gateway / BFF | in process | low | [LICENSE.txt](https://github.com/dotnet/yarp/blob/main/LICENSE.txt) |
| WolverineFx (+ EntityFrameworkCore, Postgresql, RabbitMQ, RuntimeCompilation) | 6.66.0 | MIT | outbox, inbox, messaging | in process | low | [LICENSE](https://github.com/JasperFx/wolverine/blob/main/LICENSE) |
| Npgsql.EntityFrameworkCore.PostgreSQL | 10.0.4 | PostgreSQL | EF Core provider | in process | low | [LICENSE](https://github.com/npgsql/efcore.pg/blob/main/LICENSE) |
| EFCore.NamingConventions | 10.0.1 | Apache-2.0 | snake_case naming | in process | low: keep NOTICE if present | [LICENSE.txt](https://github.com/efcore/EFCore.NamingConventions/blob/main/LICENSE.txt) |
| StackExchange.Redis (via `Aspire.StackExchange.Redis.*`) | transitive | MIT | Redis client | in process | low | [LICENSE](https://github.com/StackExchange/StackExchange.Redis/blob/main/LICENSE) |
| MailKit | 4.18.2 | MIT | SMTP client | in process | low | [LICENSE](https://github.com/jstedfast/MailKit/blob/master/LICENSE) |
| HtmlSanitizer | 9.1.982 | MIT | Orchard dependency, version pinned | in process | low | [LICENSE.md](https://github.com/mganss/HtmlSanitizer/blob/master/LICENSE.md) |
| MySqlConnector | 2.6.2 | MIT | Orchard dependency, version pinned, not used at run time (PostgreSQL) | in process | low | [LICENSE](https://github.com/mysql-net/MySqlConnector/blob/master/LICENSE) |
| SixLabors.ImageSharp (and ImageSharp.Web via Orchard) | 3.2.1 | LicenseRef-SixLabors-Split-1.0 (Apache-2.0 under conditions) | Orchard media dependency, transitive; version raised by central transitive pinning, no `PackageReference` | in process | medium: Apache-2.0 only while the conditions hold, see finding 3 | [LICENSE@v3.2.1](https://github.com/SixLabors/ImageSharp/blob/v3.2.1/LICENSE), [ImageSharp.Web](https://github.com/SixLabors/ImageSharp.Web/blob/main/LICENSE) |
| OpenTelemetry .NET | 1.18.0 | Apache-2.0 | traces, metrics, logs | in process | low | [LICENSE.TXT](https://github.com/open-telemetry/opentelemetry-dotnet/blob/main/LICENSE.TXT) |
| Testcontainers for .NET | 4.17.0 | MIT | tests only | test process | low: not shipped | [LICENSE](https://github.com/testcontainers/testcontainers-dotnet/blob/develop/LICENSE) |
| xunit.v3 | 4.0.3 | Apache-2.0 (one file MIT) | tests only | test process | low: not shipped | [LICENSE](https://github.com/xunit/xunit/blob/main/LICENSE) |
| amqplib | 2.4.2 | MIT | RabbitMQ client in our Medusa plugin | inside the Medusa image | low | [LICENSE](https://github.com/amqp-node/amqplib/blob/main/LICENSE) |
| React, React DOM | 19.3.1 | MIT | shell UI, shipped to the browser | browser bundle | low: keep notice in the bundle | [LICENSE](https://github.com/facebook/react/blob/main/LICENSE) |
| Medusa admin dashboard bundle (`@medusajs/dashboard` via `medusa build`, React, UI dependencies) | 2.23.1 | MIT (dependencies per the CI license report) | built into the Medusa image, served to tenant admins at `/apps/commerce/app` | browser bundle | low: keep notices for the bundle | [LICENSE@v2.23.1](https://github.com/medusajs/medusa/blob/v2.23.1/LICENSE) |
| Vite, `@vitejs/plugin-react` | 8.4.0, 6.3.0 (shell); `^8.3.8` (Medusa image build) | MIT | build only | build time | low: not shipped (only its output) | [vite](https://github.com/vitejs/vite/blob/main/LICENSE), [plugin-react](https://github.com/vitejs/vite-plugin-react/blob/main/LICENSE) |
| Vitest | 5.1.2 | MIT | tests only | test process | low | [LICENSE](https://github.com/vitest-dev/vitest/blob/main/LICENSE) |
| TypeScript (native compiler, 7.x line; Medusa builds with 5.x) | 7.0.2 (shell); `^5.6.2` (Medusa image) | Apache-2.0 | build only | build time | low | [typescript-go LICENSE](https://github.com/microsoft/typescript-go/blob/main/LICENSE), [TypeScript LICENSE.txt](https://github.com/microsoft/TypeScript/blob/main/LICENSE.txt) |
| jsdom | 31.0.1 | MIT (+ W3C, Unicode-3.0 for bundled parts) | tests only | test process | low | [LICENSE.txt](https://github.com/jsdom/jsdom/blob/main/LICENSE.txt) |
| Testing Library (`dom`, `react`, `jest-dom`, `user-event`) | 10.4.2, 16.3.3, 8.0.0, 14.6.13 | MIT | tests only | test process | low | [react](https://github.com/testing-library/react-testing-library/blob/main/LICENSE), [dom](https://github.com/testing-library/dom-testing-library/blob/main/LICENSE), [jest-dom](https://github.com/testing-library/jest-dom/blob/main/LICENSE), [user-event](https://github.com/testing-library/user-event/blob/main/LICENSE) |

## Findings and actions

1. **Redis 8.x is tri-licensed, not BSD.** Since Redis 8.0 the user picks one of RSALv2, SSPLv1 or AGPLv3 (Redis 7.2 and
   earlier stay BSD-3-Clause). Our use: the unmodified image as an internal session store and cache, reachable only by our
   services, never offered to tenants as a Redis service. Under **AGPLv3** the network clause (section 13) applies to a
   *modified* program that users interact with remotely; tenants never talk to Redis and we do not modify it, so no source
   offer is due. Under **RSALv2** the restriction is on commercializing Redis or providing its functionality to third
   parties as a managed service; using it as a backend does not do that. **Conclusion: allowed, on the condition that we
   never modify Redis and never expose it (or Redis-as-a-service) to tenants.** Decision for production: prefer
   **Valkey** (BSD-3-Clause, [COPYING](https://github.com/valkey-io/valkey/blob/unstable/COPYING)), a protocol-compatible
   fork, to stay on an OSI license. The switch is configuration only: override the image of the `AddRedis` resource
   (`WithImage("valkey/valkey")` + `WithImageTag(...)`) or use the Aspire Valkey hosting integration; StackExchange.Redis
   and our code stay unchanged. Re-run the integration tests after the switch.
2. **Medusa: MIT core, proprietary Enterprise packages kept out of the image.** `@medusajs/medusa` 2.23.1 lists
   `@medusajs/rbac`, `@medusajs/auth-oidc` and `@medusajs/audit` as dependencies, so a plain `npm ci` would copy them
   into our image. Their license allows use "only under a separate, valid commercial agreement with MedusaJS, Inc.";
   enabling an Enterprise feature flag counts as a representation that you hold one. What we did: `apps/medusa/package.json`
   maps the three names to a local empty stub (`file:stubs/medusa-enterprise`, MIT) as direct dependencies and as npm
   `overrides`, so npm never downloads the real packages. The stub throws when loaded. Medusa loads these packages only
   when a license key covers the feature (`load-internal.js` of the modules SDK, `define-config.js`), so it runs
   without them: `medusa build` (server and admin), `db:migrate` on an empty database, seed, start, the admin API and the
   admin SPA were checked. ENTERPRISE-LICENSE.md lists exactly these three paths and says everything outside them stays
   MIT, including the middleware, workflows, types, module links and dashboard pages that integrate with them, so the
   MIT code that mentions them is not a problem. We do not register these modules or set their flags
   (`apps/medusa/medusa-config.ts`), and the platform provides RBAC and SSO itself; that file and the feature flags are
   not checked automatically (Medusa loads the modules only with a license key, and the stub throws if they are loaded). The return of the packages is
   prevented three ways: the lock file and `overrides` pin the three names to the stub, the stub throws, and
   `apps/medusa/license-check/check-enterprise-packages.mjs` runs in the Docker build (both stages, in the same `RUN` as
   `npm ci`) and in CI (job `medusa`). It fails on a changed stub (exact files, pinned hash) or a lost `package.json` mapping, on a lock entry other than the stub link, on any `@medusajs/*` package
   with a license other than MIT (so a fourth Enterprise package is noticed), and on an installed real copy or a license
   file naming the "Medusa Enterprise Edition". **Condition:** re-check on every Medusa upgrade (see
   `apps/medusa/README.md`). Written confirmation from Medusa for unused copies is no longer needed before production,
   because there are none. The SBOM and Trivy report still list the three names without a version, as links to
   `@onebiz/medusa-enterprise-stub` (MIT), because `@medusajs/medusa` declares them. Images built before this change
   still contain the packages (local development images only; none was published). Earlier MIT releases stay MIT.
3. **SixLabors.ImageSharp: Apache-2.0 only under a condition.** Six Labors Split License 1.0: Apache-2.0 applies if
   "You are consuming the Work in for use in software licensed under an Open Source or Source Available license", or
   "as a Transitive Package Dependency" ("any Work in Object form that is installed indirectly by a third party dependency
   unrelated to Six Labors"), or as a Direct Package Dependency of a for-profit with "less than 1M USD annual gross
   revenue" (or of a non-profit / registered charity). "For all other scenarios" the Six Labors Commercial License is
   required. We meet two grounds today: the repository is MIT, and ImageSharp is installed by Orchard Core (no
   `PackageReference` of ours; the central transitive pin only raises the version). **Condition to keep:** no project of
   ours references `SixLabors.*` directly and our code does not call it. If a closed-source product with revenue of
   1M USD or more ever adds a direct reference, a commercial license is due.
4. **Attribution / NOTICE duty.** MIT, BSD-3-Clause, PostgreSQL and Apache-2.0 all require keeping the copyright and
   license text with copies we distribute. For a hosted service that means: both browser bundles (the shell with React, and the Medusa admin dashboard that
   `medusa build` compiles from Medusa's admin packages, React and their UI dependencies) and anything we
   hand out (images, packages) carry the notices, and the product offers a "third-party notices" page generated from the
   CI license report. Apache-2.0 components need their NOTICE files reproduced if they have one. BSD-3-Clause (Orchard
   Core) forbids using the contributors' names to endorse our product.
5. **Copyleft that only bites on modification.** RabbitMQ (MPL-2.0) is file-level copyleft: we run it unmodified, so
   nothing is due. The Debian packages in `node:22.22-bookworm-slim` include GPL software, unmodified; source duties apply
   only if we distribute the image to third parties, and the image SBOM lists them.
6. **Dev-only tools are not shipped.** Mailpit, Aspire AppHost and CommunityToolkit hosting, pgAdmin, Testcontainers,
   xunit, Vite, Vitest, TypeScript, jsdom and Testing Library never run in production or ship in an artifact (except
   build output). Their licenses are permissive anyway.
7. **No AGPL / SSPL / BSL item is triggered by network use.** The non-OSI or conditional items are Redis (finding 1,
   RSALv2 / SSPL / AGPL), the Medusa Enterprise packages (finding 2, proprietary, replaced by a stub) and ImageSharp (finding 3, Split
   License); no other component in the tables is AGPL, SSPL, BSL or source-available. Keep it that way: CI should fail the license report on
   new AGPL, SSPL, BUSL, Commons Clause or unknown licenses unless an entry here allows them.

## Not used / rejected

Listed in `README.md` as considered and rejected for license or fit. Licenses re-checked at the primary source:

| Project | License found | Why rejected |
|---|---|---|
| nopCommerce | nopCommerce Public License 4.0 = AGPL-3.0 plus a mandatory visible "powered by nopCommerce" link on each UI screen ([LICENSE.md](https://github.com/nopSolutions/nopCommerce/blob/develop/LICENSE.md)); commercial license available | network copyleft and a branding duty in a white-label SaaS. (The README still says "GPLv3"; the current license is AGPL-based.) |
| Smartstore | AGPL-3.0 ([repository](https://github.com/smartstore/Smartstore)) | network copyleft |
| GrandNode | GPL-3.0 ([repository](https://github.com/grandnode/grandnode2)) | copyleft on any distributed modification |
| Twenty CRM | AGPL-3.0, with files marked Enterprise under a commercial license ([LICENSE](https://github.com/twentyhq/twenty/blob/main/LICENSE)) | AGPL network clause on a modified hosted CRM |
| Lago | AGPL-3.0 ([repository](https://github.com/getlago/lago)) | AGPL network clause |
| Odoo | LGPL-3.0 (Community, [LICENSE](https://github.com/odoo/odoo/blob/master/LICENSE)) | rejected for fit (too heavy for a prototype), not for license |
