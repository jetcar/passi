FROM node:24-alpine AS webui

WORKDIR /web/WebApp/vue-project
COPY WebApp/vue-project/package.json ./
RUN npm install --no-audit --no-fund
COPY WebApp/vue-project ./
RUN npm run build

WORKDIR /web/OpenIDC/vue-project
COPY OpenIDC/vue-project/package.json ./
RUN npm install --no-audit --no-fund
COPY OpenIDC/vue-project ./
RUN npm run build

FROM rust:1.98.1-alpine AS build

RUN apk add --no-cache musl-dev cargo-auditable

WORKDIR /src
COPY backend-rust/Cargo.toml backend-rust/Cargo.lock ./
COPY backend-rust/vendor ./vendor
COPY backend-rust/migrations ./migrations
COPY backend-rust/src ./src
RUN cargo auditable build --release --locked

FROM alpine:3.25

ARG OS_PATCH_RUN_ID=local
RUN echo "os-patch-run=${OS_PATCH_RUN_ID}" >/dev/null \
    && apk upgrade --no-cache \
    && apk add --no-cache ca-certificates curl mimalloc2 \
    && adduser -D -u 1001 appuser

WORKDIR /app
COPY --from=build /src/target/release/passi-backend /usr/local/bin/passi-backend
COPY backend-rust/THIRD-PARTY-NOTICES.md /app/THIRD-PARTY-NOTICES.md
COPY OpenIDC/wwwroot ./openidc
COPY --from=webui /web/OpenIDC/wwwroot ./openidc
COPY --from=webui /web/WebApp/wwwroot ./webapp

ENV LD_PRELOAD=/usr/lib/libmimalloc.so.2
ENV PASSI_RUST_LISTEN=0.0.0.0:5088
ENV PASSI_OIDC_WWWROOT=/app/openidc
USER appuser
EXPOSE 5088
HEALTHCHECK --interval=10s --timeout=5s --start-period=30s --retries=3 \
    CMD curl -fsS http://127.0.0.1:5088/passiapi/api/status || exit 1

ENTRYPOINT ["/usr/local/bin/passi-backend"]
