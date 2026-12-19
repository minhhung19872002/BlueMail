# Web SPA: built with Node, served as static files by Caddy. /config.json is written at start from env,
# so one image serves every installation.
FROM node:22.23.5-alpine3.24 AS build
WORKDIR /web
COPY web/package.json web/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY web/ ./
RUN npx vitest run && npx tsc -b --noEmit && npx vite build

FROM caddy:2.10.2-alpine
COPY --from=build /web/dist /srv
COPY deploy/docker/web.Caddyfile /etc/caddy/Caddyfile
COPY deploy/docker/web-entrypoint.sh /usr/local/bin/web-entrypoint
# Not root (BUG-253): /srv is the user's so the entrypoint can write /config.json; Caddy keeps its state in /data and /config.
# The image's caddy carries the file capability cap_net_bind_service, which a container without capabilities refuses to run
# (BUG-261); it listens on 8080 and needs none: a plain copy leaves the capability behind.
RUN chmod 0755 /usr/local/bin/web-entrypoint \
 && addgroup -S -g 10001 bluemail && adduser -S -D -H -u 10001 -G bluemail bluemail \
 && chown -R bluemail:bluemail /srv /data /config \
 && cp /usr/bin/caddy /tmp/caddy && mv /tmp/caddy /usr/bin/caddy
USER bluemail
EXPOSE 8080
ENTRYPOINT ["/usr/local/bin/web-entrypoint"]
