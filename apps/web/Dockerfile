FROM node:24.14.0-bookworm-slim@sha256:d8e448a56fc63242f70026718378bd4b00f8c82e78d20eefb199224a4d8e33d8 AS dependencies
WORKDIR /workspace
ARG https_proxy
ARG MCOP_NPM_REGISTRY=https://registry.npmjs.org
ENV CI=true \
    NODE_OPTIONS=--dns-result-order=ipv4first \
    npm_config_registry=$MCOP_NPM_REGISTRY
RUN npm install --global --ignore-scripts pnpm@10.34.0
COPY package.json pnpm-lock.yaml pnpm-workspace.yaml .npmrc ./
COPY apps/web/package.json apps/web/package.json
COPY packages/api-client/package.json packages/api-client/package.json
COPY tests/browser/package.json tests/browser/package.json
RUN --mount=type=cache,id=mcop-pnpm-store-v10,target=/root/.local/share/pnpm/store \
    pnpm \
        --config.fetch-retries=5 \
        --config.fetch-retry-mintimeout=10000 \
        --config.fetch-retry-maxtimeout=120000 \
        --config.fetch-timeout=60000 \
        install \
        --filter @mcop/web... \
        --frozen-lockfile \
        --ignore-scripts \
        --network-concurrency=8

FROM dependencies AS build
ARG MCOP_PRODUCT_VERSION=2.0.0-rc.10
ARG MCOP_BUILD_COMMIT=development
ARG MCOP_BUILD_TIME=unknown
COPY apps/web/app/ apps/web/app/
COPY apps/web/components/ apps/web/components/
COPY apps/web/features/ apps/web/features/
COPY apps/web/lib/ apps/web/lib/
COPY apps/web/public/ apps/web/public/
COPY apps/web/eslint.config.mjs apps/web/next-env.d.ts apps/web/next.config.ts apps/web/postcss.config.mjs apps/web/proxy.ts apps/web/tsconfig.json apps/web/
COPY packages/api-client/src/ packages/api-client/src/
ARG MCOP_API_PROXY_TARGET=http://api:8080
ENV MCOP_API_PROXY_TARGET=$MCOP_API_PROXY_TARGET \
    NEXT_PUBLIC_MCOP_PRODUCT_VERSION=$MCOP_PRODUCT_VERSION \
    NEXT_PUBLIC_MCOP_BUILD_COMMIT=$MCOP_BUILD_COMMIT \
    NEXT_PUBLIC_MCOP_BUILD_TIME=$MCOP_BUILD_TIME \
    NEXT_TELEMETRY_DISABLED=1
RUN pnpm --filter @mcop/web build

FROM node:24.14.0-bookworm-slim@sha256:d8e448a56fc63242f70026718378bd4b00f8c82e78d20eefb199224a4d8e33d8 AS runtime
ARG MCOP_PRODUCT_VERSION=2.0.0-rc.10
ARG MCOP_BUILD_COMMIT=development
ARG MCOP_BUILD_TIME=unknown
LABEL org.opencontainers.image.title="MCOP Web" \
      org.opencontainers.image.version=$MCOP_PRODUCT_VERSION \
      org.opencontainers.image.revision=$MCOP_BUILD_COMMIT \
      org.opencontainers.image.created=$MCOP_BUILD_TIME
RUN apt-get update \
    && apt-get upgrade --yes \
    && rm -rf /var/lib/apt/lists/* \
        /usr/local/lib/node_modules/npm \
        /usr/local/lib/node_modules/corepack \
        /opt/yarn-v* \
    && rm -f /usr/local/bin/npm /usr/local/bin/npx /usr/local/bin/corepack \
        /usr/local/bin/yarn /usr/local/bin/yarnpkg /usr/local/bin/pnpm /usr/local/bin/pnpx
WORKDIR /app
ENV NODE_ENV=production \
    NEXT_TELEMETRY_DISABLED=1 \
    HOSTNAME=0.0.0.0 \
    PORT=3000
COPY --from=build --chown=node:node /workspace/apps/web/.next/standalone ./
COPY --from=build --chown=node:node /workspace/apps/web/.next/static ./apps/web/.next/static
COPY --from=build --chown=node:node /workspace/apps/web/public ./apps/web/public
EXPOSE 3000
USER node
CMD ["node", "apps/web/server.js"]
