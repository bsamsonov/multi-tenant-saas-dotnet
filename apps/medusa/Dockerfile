# One image for every tenant store; the AppHost runs one container per tenant with its own database.
FROM node:22.22-bookworm-slim AS build
WORKDIR /app
COPY package.json package-lock.json ./
# The Medusa Enterprise packages (proprietary) are replaced by an empty stub through the lock file; the check fails the
# build if a real copy or a changed stub is found (see README.md, "Enterprise packages").
COPY stubs ./stubs
COPY license-check ./license-check
RUN npm ci --no-audit --no-fund && node license-check/check-enterprise-packages.mjs . --require-installed
COPY . .
# COPY . . brings the stub from the context again: check the tree that the final stage will copy (a bad stub fails the
# build here, before the final stage exists).
RUN node license-check/check-enterprise-packages.mjs . --require-installed
# The admin SPA bakes the public backend URL (the gateway origin) at build time: one image per gateway origin.
ARG MEDUSA_BACKEND_URL=https://localhost:7008/apps/commerce
# The build loads medusa-config.ts, which requires the secrets; real values are set only at run time.
RUN JWT_SECRET=build COOKIE_SECRET=build MEDUSA_BACKEND_URL="$MEDUSA_BACKEND_URL" npx medusa build

FROM node:22.22-bookworm-slim
ENV NODE_ENV=production
WORKDIR /app/.medusa/server
COPY --from=build /app/.medusa/server ./
# The stub copied here was checked in the build stage; the check below runs on it again before any layer with packages.
COPY --from=build /app/stubs ./stubs
COPY --from=build /app/license-check/check-enterprise-packages.mjs ./license-check/
# Check in the same RUN as npm ci: a layer with a real Enterprise package must never be committed.
RUN npm ci --omit=dev --no-audit --no-fund && node license-check/check-enterprise-packages.mjs . --require-installed \
    && npm cache clean --force
COPY docker-entrypoint.sh /usr/local/bin/
# Uploaded files (the local file provider) live here; the config also reads the public URL at run time.
ARG MEDUSA_BACKEND_URL=https://localhost:7008/apps/commerce
ENV MEDUSA_BACKEND_URL=$MEDUSA_BACKEND_URL
RUN mkdir static && chown node:node static
USER node
EXPOSE 9000
ENTRYPOINT ["docker-entrypoint.sh"]
