# OneBiz: multi-tenant SaaS platform on .NET, built from open-source parts

[![CI](https://github.com/bsamsonov/multi-tenant-saas-dotnet/actions/workflows/ci.yml/badge.svg)](https://github.com/bsamsonov/multi-tenant-saas-dotnet/actions/workflows/ci.yml)

A working prototype of the platform layer that turns independent open-source applications into **one SaaS product:
one login, one subscription, one UI, isolated tenants.** A small business gets an online store (Medusa), a website with
a shop (Orchard Core), a CRM view of its customers, sales reports and billing.

The business features are thin on purpose. The subject of this repository is what sits between them: identity, tenants,
plans and module entitlements, commissions, integration events, data ownership and isolation.

**C# / ASP.NET Core (.NET 10) · EF Core · YARP · .NET Aspire · Wolverine + RabbitMQ · PostgreSQL · Redis · Keycloak ·
Orchard Core · Medusa (Node.js) · React + TypeScript**

| Application shell: one login, tenant switcher, plan badges | Tenant site: catalog, cart, checkout |
|---|---|
| ![Shell dashboard with the tenant switcher and plan badges](docs/images/shell.jpg) | ![Landing page of a tenant's shop](docs/images/storefront.jpg) |
| **Store admin opened from the shell without a second login** | **Checkout on the tenant's own origin** |
| ![Medusa admin opened through the gateway](docs/images/store-admin.jpg) | ![Checkout page](docs/images/checkout.jpg) |

## What to look at

| Problem | Solution | Code | Decision |
|---|---|---|---|
| Tenant data isolation | Three models (see below). In the control plane PostgreSQL itself filters rows: forced row-level security and a least-privilege role, so a forgotten `WHERE` leaks nothing | [interceptor](src/OneBiz.Platform.Data/Tenancy/TenantConnectionInterceptor.cs), [isolation tests](tests/OneBiz.IsolationTests/RowLevelSecurityTests.cs) | [ADR-002](docs/adr/0002-tenant-isolation-models.md), [ADR-003](docs/adr/0003-row-level-security-and-app-role.md) |
| One login | BFF: OIDC code flow + PKCE + PAR, tokens only on the server, tenant switch, back-channel logout; single sign-on into both third-party admins | [Gateway/Auth](src/OneBiz.Gateway/Auth), [Gateway/Bff](src/OneBiz.Gateway/Bff), [Website.Sso](src/OneBiz.Website.Sso) | [ADR-009](docs/adr/0009-single-sign-on-into-the-commerce-admin.md), [ADR-014](docs/adr/0014-single-sign-on-into-the-site-admin.md) |
| Subscriptions and module entitlements | Plans unlock modules at the gateway through ASP.NET Core authorization policies; rate limits follow the plan | [Entitlements](src/OneBiz.Gateway/Entitlements), [RateLimiting](src/OneBiz.Gateway/RateLimiting) | [ADR-004](docs/adr/0004-entitlements-and-rate-limits-at-the-gateway.md) |
| Billing by commission | Append-only ledger at the plan rate in force when the payment was captured | [CommissionLedger](src/OneBiz.Platform/Billing/CommissionLedger.cs) | [ADR-010](docs/adr/0010-commission-ledger.md) |
| Integrating applications without forking them | Medusa subscribers and an SSO endpoint, Orchard modules and a theme, adapters in the gateway | [apps/medusa](apps/medusa), [Website.Storefront](src/OneBiz.Website.Storefront), [Gateway/Commerce](src/OneBiz.Gateway/Commerce) | [ADR-007](docs/adr/0007-commerce-store-per-tenant.md), [ADR-015](docs/adr/0015-storefront-reads-the-commerce-store-server-side.md) |
| Reliable events | Transactional outbox and an inbox table in the platform, read models under row-level security | [Platform/Commerce](src/OneBiz.Platform/Commerce), [Contracts](src/OneBiz.Contracts) | [ADR-005](docs/adr/0005-integration-events-with-a-transactional-outbox.md), [ADR-008](docs/adr/0008-commerce-events-into-the-control-plane.md) |
| Provisioning across systems | Signup with compensation (Keycloak + PostgreSQL); websites reconciled to a desired state | [Platform/Provisioning](src/OneBiz.Platform/Provisioning), [SiteReconciler](src/OneBiz.Platform/Websites/SiteReconciler.cs) | [ADR-006](docs/adr/0006-tenant-signup-across-keycloak-and-postgres.md), [ADR-013](docs/adr/0013-desired-state-site-provisioning.md) |
| Unified front end | One React shell; third-party admins open as separate pages, never in frames; one browser origin per tenant site | [web/shell](web/shell) | [ADR-016](docs/adr/0016-one-browser-origin-per-tenant-site.md), [ADR-017](docs/adr/0017-one-react-shell-instead-of-micro-frontends.md) |
| Security and supply chain | Threat model that links controls to code and tests, license register, SBOM, pinned CI actions | [CI](.github/workflows/ci.yml) | [threat model](docs/threat-model.md), [license register](docs/oss-license-register.md) |

All 17 decisions are in [docs/adr](docs/adr).

## Architecture

```mermaid
flowchart TB
  browser["Browser"]
  subgraph own["Own code (.NET)"]
    gw["Gateway: ASP.NET Core + YARP, BFF<br/>sessions, tenant, entitlements, rate limits<br/>serves the React shell"]
    plat["Platform: control plane API<br/>tenants, plans, commissions, Customer 360, reports"]
  end
  subgraph oss["Open-source applications, extended without forks"]
    kc["Keycloak<br/>organizations = tenants"]
    web["Orchard Core<br/>tenant sites, shop"]
    med["Medusa (Node.js)<br/>one store per tenant"]
  end
  redis[("Redis<br/>sessions, cache")]
  mq{{"RabbitMQ"}}
  pdb[("PostgreSQL<br/>control plane, RLS")]
  wdb[("PostgreSQL<br/>sites")]
  mdb[("PostgreSQL<br/>database per store")]

  browser -->|"app :7008, sites :7010"| gw
  browser -->|"login"| kc
  gw -->|"OIDC"| kc
  gw --> redis
  gw -->|"token + tenant"| plat
  gw -->|"sites"| web
  gw -->|"store API, admin"| med
  plat --> pdb
  plat -->|"organizations"| kc
  plat -->|"desired state"| web
  web -->|"admin sign-in"| kc
  web -->|"catalog, cart, checkout"| med
  web --> wdb
  med --> mdb
  med -.->|"commerce.*"| mq
  plat -.->|"tenant.*, subscription.*"| mq
  mq -.-> plat
  mq -.->|"subscription.*"| gw
```

### Three isolation models in one system

| Component | Model | How | Why |
|---|---|---|---|
| Control plane (own code) | **Pool** | Shared database, `tenant_id` on tenant-owned rows, forced row-level security, EF Core query filters as a second line | Own code, cheap per tenant, and the database enforces the boundary |
| Websites (Orchard Core) | **Bridge** | One process, one Orchard tenant and table prefix per site | Orchard supports multi-tenancy itself |
| Commerce (Medusa) | **Silo** | One container and database per tenant | Medusa has no multi-tenancy; adding it would mean a fork |

### Who owns the data

| Data | Owner | Who else reads it |
|---|---|---|
| Tenants, plans, subscriptions, entitlements | Platform | Gateway (cache) |
| Users, organizations, `tenant-admin` role | Keycloak | Everyone, through tokens |
| Products, orders, payments, shop customers | Medusa | Platform (read models from events), sites (Store API) |
| Pages and content | Orchard Core | nobody |
| Commission ledger, monthly statement | Platform | nobody |

No module writes to another module's database ([ADR-001](docs/adr/0001-module-boundaries-and-data-ownership.md)).

### Plans (illustrative)

| Plan | Price / month | Transaction fee | Adds |
|---|---|---|---|
| Free | 0 | 1% | CRM, commerce |
| Growth | 29 | 0.5% | website with a shop, inventory \* |
| Pro | 99 | 0.5% | reports, integrations \* |
| Business | 199 | 0.25% | custom roles \* |
| Enterprise | custom | custom | public API \*, data import \* |

\* Catalog entry only: the plan lists the entitlement, the module behind it does not exist.

## Run it

You need the .NET 10 SDK (10.0.4xx, pinned in `global.json`), Docker with `buildx`, and Node.js 22.22+ or 24.15+.

```bash
dotnet dev-certs https --trust
dotnet run --project src/OneBiz.AppHost
```

Aspire starts everything (PostgreSQL, Redis, RabbitMQ, Keycloak, MailPit, two Medusa stores, the .NET services and the
shell build) and prints the dashboard URL. The first start builds the Medusa image. Then open <https://localhost:7008>.

| User (password `demo`, local Keycloak only) | Tenants |
|---|---|
| `alice` | `bakery-a` (Free) and `bakery-b` (Growth), tenant admin |
| `bob` | `bakery-a`, plain member |

On Linux, if services cannot reach Keycloak over TLS:
`export SSL_CERT_DIR="$HOME/.aspnet/dev-certs/trust:/usr/lib/ssl/certs"`.

### Ten-minute tour

1. Log in as `alice`. Open **Commerce** and the store admin: no second login.
2. In `bakery-a` open **Website**: the Free plan does not include it. Press **Upgrade to Growth**; the platform
   provisions a site at <https://bakery-a.dev.localhost:7010/> (allow a few seconds).
3. Buy something there. **Customers** in the shell shows the buyer and the owner's email is in MailPit.
   Capture the payment in the store admin, and **Billing** shows the commission at the plan's rate.
4. Switch to `bakery-b`: nothing of `bakery-a` is visible.
5. Open the trace in the Aspire dashboard: the captured payment goes from Medusa through RabbitMQ to the platform handler
   and the ledger insert, with `onebiz.tenant_id` on the platform spans.
6. Comment out the `ENABLE ROW LEVEL SECURITY` statement of `subscriptions` in the
   [migration](src/OneBiz.Platform.Data/Migrations/20261128092135_RowLevelSecurity.cs), run
   `dotnet test --project tests/OneBiz.IsolationTests` and watch the isolation tests fail.

### Tests

```bash
dotnet test --max-parallel-test-modules 1   # needs Docker: PostgreSQL, Redis and Keycloak in Testcontainers
cd web/shell && npm ci && npm test          # Vitest
```

The build treats warnings as errors. CI runs the same tests plus a Trivy scan, SBOM and license report
([details](docs/guide/ci.md)).

## What is real, what is not

**Works end to end:** login and tenant switch, single sign-on into both admins, row-level isolation, plan changes and
entitlements, rate limits, events with outbox and inbox, commission ledger, Customer 360, reports, owner emails, website
provisioning, shop with cart and checkout, tracing.

**Simplified or missing:**

- Payments use Medusa's built-in system provider; no real money moves. Subscriptions are not charged and there are no
  invoices, only a monthly commission statement.
- Medusa stores are declared in the AppHost. A tenant created by signup has no store (`404`).
- Signup has an API but no screen in the shell.
- Medusa publishes events without an outbox, so a broker outage can lose one.
- `tenant-admin` is a role of the whole realm: an admin of one tenant who is a plain member of another is admin in both.
- Entitlements are enforced at the gateway only, and rate limits are counted per gateway instance.
- It runs on a developer machine. There is no cloud deployment and no production hardening.

The full list of gaps and what production would need: [threat model, sections 4 and 5](docs/threat-model.md).

## Why these open-source projects

| Project | License | Role | Why |
|---|---|---|---|
| [Medusa v2](https://github.com/medusajs/medusa) | MIT (core) | Catalog, cart, orders, payments | Modular headless commerce, and a non-.NET application behind a .NET platform. RBAC and SSO are in its Enterprise edition, so the platform provides them |
| [Orchard Core](https://github.com/OrchardCMS/OrchardCore) | BSD-3-Clause | Websites and storefront | .NET, multi-tenant, extended with modules |
| [Keycloak](https://www.keycloak.org/) | Apache-2.0 | Identity, SSO | Organizations map to tenants inside one realm |
| [YARP](https://github.com/dotnet/yarp) | MIT | Gateway | A reverse proxy as an ASP.NET Core library, so auth and entitlements stay in C# |

Rejected for license or fit: nopCommerce, Smartstore, GrandNode, Twenty CRM, Lago, Odoo. The reasons, and the notable
licenses in use (Redis 8, Medusa Enterprise packages, ImageSharp), are in the
[license register](docs/oss-license-register.md).

## Documentation

| Topic | |
|---|---|
| Request authentication, sessions, CSRF | [guide/authentication.md](docs/guide/authentication.md) |
| Signup, plans, module access, rate limits | [guide/signup-and-plans.md](docs/guide/signup-and-plans.md) |
| Medusa stores and admin single sign-on | [guide/commerce.md](docs/guide/commerce.md) |
| Orchard sites, provisioning, storefront, shop | [guide/website.md](docs/guide/website.md) |
| Events, read models, notifications, reports | [guide/events.md](docs/guide/events.md) |
| React shell | [guide/shell.md](docs/guide/shell.md) |
| CI and supply chain | [guide/ci.md](docs/guide/ci.md) |
| Threat model | [threat-model.md](docs/threat-model.md) |
| Licenses | [oss-license-register.md](docs/oss-license-register.md) |

```
src/
  OneBiz.AppHost/               Aspire orchestration of the whole system
  OneBiz.Gateway/               YARP gateway and BFF
  OneBiz.Platform/              control plane API
  OneBiz.Platform.Data/         EF Core model, migrations, row-level security
  OneBiz.MigrationService/      applies migrations and dev seed data, then exits
  OneBiz.Contracts/             integration event schemas
  OneBiz.ServiceDefaults/       OpenTelemetry, health checks, resilience
  OneBiz.Website/               Orchard Core host
  OneBiz.Website.Provisioning/  desired-state API for tenant sites
  OneBiz.Website.Sso/           Keycloak sign-in to the site admin
  OneBiz.Website.Storefront/    catalog, cart and checkout on the site
  OneBiz.Website.ShopTheme/     shop theme and demo photos
apps/medusa/                    Medusa store: image, event subscribers, SSO endpoint
web/shell/                      React + TypeScript shell
infra/keycloak/                 realm import
tests/                          gateway, platform, website and isolation tests
docs/                           guides, ADRs, threat model, license register
```

Schema changes: `dotnet tool restore`, then
`dotnet ef migrations add <Name> --project src/OneBiz.Platform.Data --output-dir Migrations`.

## License

MIT, see [LICENSE](LICENSE). Third-party components keep their own licenses; photo credits are in
[CREDITS.md](src/OneBiz.Website.ShopTheme/CREDITS.md).
