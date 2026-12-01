# Postgres 17 + PostGIS 3 for local development and tests, same packages as the homelab's shared
# instance (postgis/postgis has no arm64 image). Used by docker-compose.yml and Testcontainers.
FROM postgres:17-bookworm
RUN set -eux; apt-get update; \
    apt-get install -y --no-install-recommends postgresql-17-postgis-3; \
    rm -rf /var/lib/apt/lists/*
