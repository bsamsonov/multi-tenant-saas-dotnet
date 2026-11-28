#!/bin/sh
# Brings the tenant's store database up to date, seeds it once, then serves the API.
# Both steps are idempotent, so a restarted container converges to the same state.
set -eu
medusa=./node_modules/.bin/medusa
"$medusa" db:migrate
"$medusa" exec ./src/scripts/seed-tenant.js
# exec: the server becomes PID 1 and receives SIGTERM from `docker stop` directly.
exec "$medusa" start
