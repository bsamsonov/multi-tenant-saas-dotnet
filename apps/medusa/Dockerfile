# One image for every tenant store; the AppHost runs one container per tenant with its own database.
FROM node:22.22-bookworm-slim AS build
WORKDIR /app
COPY package.json package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY . .
# The admin SPA bakes the public backend URL (the gateway origin) at build time: one image per gateway origin.
ARG MEDUSA_BACKEND_URL=https://localhost:7008/apps/commerce
# The build loads medusa-config.ts, which requires the secrets; real values are set only at run time.
RUN JWT_SECRET=build COOKIE_SECRET=build MEDUSA_BACKEND_URL="$MEDUSA_BACKEND_URL" npx medusa build

FROM node:22.22-bookworm-slim
ENV NODE_ENV=production
WORKDIR /app/.medusa/server
COPY --from=build /app/.medusa/server ./
RUN npm ci --omit=dev --no-audit --no-fund && npm cache clean --force
COPY docker-entrypoint.sh /usr/local/bin/
# Uploaded files (the local file provider) live here; the config also reads the public URL at run time.
ARG MEDUSA_BACKEND_URL=https://localhost:7008/apps/commerce
ENV MEDUSA_BACKEND_URL=$MEDUSA_BACKEND_URL
RUN mkdir static && chown node:node static
USER node
EXPOSE 9000
ENTRYPOINT ["docker-entrypoint.sh"]
