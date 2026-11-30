#!/bin/sh
# Writes the runtime configuration of the SPA, then serves it.
set -eu

main() {
  : "${BM_BLUEID_PORTAL:?BM_BLUEID_PORTAL is required (public URL of the BlueID portal, docs/13)}"
  printf '{"apiBase":"","blueIdPortal":"%s"}\n' "$BM_BLUEID_PORTAL" > /srv/config.json
  exec caddy run --config /etc/caddy/Caddyfile --adapter caddyfile
}

main "$@"
