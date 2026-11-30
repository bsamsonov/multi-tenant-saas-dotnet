#!/bin/sh
# Brings the tenant's store database up to date, seeds it once, then serves the API.
# All steps are idempotent, so a restarted container converges to the same state.
set -eu
medusa=./node_modules/.bin/medusa
"$medusa" db:migrate
"$medusa" exec ./src/scripts/seed-tenant.js
# Only for a store with ONEBIZ_DEMO_ASSETS_URL (ONEBIZ_DEMO_SHOP names the catalog, default golden-crust); the Medusa CLI boot it costs is skipped otherwise.
if [ -n "${ONEBIZ_DEMO_ASSETS_URL:-}" ]; then
  "$medusa" exec ./src/scripts/seed-demo-shop.js
fi
# exec: the server becomes PID 1 and receives SIGTERM from `docker stop` directly.
exec "$medusa" start
