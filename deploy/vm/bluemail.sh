#!/bin/sh
# BlueMail on the shared BlueStar VM (docs/14 section 5): images from GHCR, never built here; the shared proxy-caddy serves
# the web and obtains the mail certificates. Run from the repository checkout on the VM.
#   deploy/vm/bluemail.sh up <commit>   pull that version, start it, check /health, go back to the previous one if unhealthy
#   deploy/vm/bluemail.sh init          once, after the first `up` of postgres/valkey/s3: Garage layout, buckets, key
#   deploy/vm/bluemail.sh backup [dir]   database + buckets into dir (default ~/bluemail-backups/nightly, newest 7 kept);
#                                        nightly from cron (docs/14 section 7); copy them off the VM as well
#   deploy/vm/bluemail.sh ps | logs [service] | down
# Needs deploy/.env (BM_IMAGE_REPO=ghcr.io/minhhung19872002 and the values of docs/14 section 5).
set -eu

env_file=deploy/.env
export COMPOSE_PROJECT_NAME=bluemail
compose() { docker compose --env-file "$env_file" -f deploy/docker-compose.yml -f deploy/vm/docker-compose.vm.yml "$@"; }

pull() {
  repo=$(grep '^BM_IMAGE_REPO=' "$env_file" | cut -d= -f2-)
  [ -n "$repo" ] || { echo "BM_IMAGE_REPO is not set in $env_file" >&2; exit 2; }
  # The VM's ~/.docker keeps an old ghcr login that breaks manifest queries; the packages are public (docs/04).
  cfg=$(mktemp -d)
  for image in bluemail-server bluemail-web; do
    docker --config "$cfg" pull "$repo/$image:$1"
  done
  rm -rf "$cfg"
}

# Our own older images only, this version and the previous one stay (for going back): every up pulled two more, and 78 of
# them (about 18 GB) were filling the disk of the shared VM (BUG-275).
prune() {
  repo=$(grep '^BM_IMAGE_REPO=' "$env_file" | cut -d= -f2-)
  docker images --format '{{.Repository}}:{{.Tag}}' \
    | grep -E "^$repo/bluemail-(server|web):[0-9a-f]+\$" \
    | grep -v -e ":$1\$" -e ":${2:-none}\$" \
    | xargs -r docker image rm >/dev/null 2>&1 || true
}

# Up = the API answers /health and every service runs, healthy where it has a check. The API alone said "up" while the web
# server was restarting in a loop and the site answered 502 (BUG-268).
healthy() {
  for _ in $(seq 1 "${BM_HEALTH_TRIES:-90}"); do
    states=$(compose ps -a --format '{{.Service}} {{.State}} {{.Health}}')
    if compose exec -T api /usr/local/bin/bluemail healthcheck >/dev/null 2>&1 \
       && [ -n "$states" ] && ! printf '%s\n' "$states" | grep -Evq '^[a-z0-9_-]+ running( healthy)? *$'; then
      return 0
    fi
    sleep 2
  done
  printf '%s\n' "$states" >&2
  return 1
}

main() {
  [ -f "$env_file" ] || { echo "$env_file is missing (docs/14 section 5)" >&2; exit 2; }
  case "${1:-}" in
    up)
      version="${2:?usage: $0 up <commit>}"
      # A commit id only: it goes into an image tag and a sed expression on deploy/.env (BUG-268).
      case "$version" in
        *[!0-9a-f]*|"") echo "not a commit id: $version" >&2; exit 2 ;;
      esac
      [ "${#version}" -ge 7 ] && [ "${#version}" -le 40 ] || { echo "not a commit id: $version" >&2; exit 2; }
      previous=$(grep '^BM_VERSION=' "$env_file" | cut -d= -f2-)
      pull "$version"
      sed -i "s/^BM_VERSION=.*/BM_VERSION=$version/" "$env_file"
      compose up -d --no-build --remove-orphans
      if ! healthy; then
        echo "BlueMail $version is not healthy; going back to ${previous:-nothing}" >&2
        if [ -n "$previous" ]; then
          sed -i "s/^BM_VERSION=.*/BM_VERSION=$previous/" "$env_file"
          compose up -d --no-build
        fi
        exit 1
      fi
      prune "$version" "$previous"
      echo "BlueMail $version is up (previous: ${previous:-none})."
      ;;
    init)
      compose up -d --no-build postgres valkey s3
      sh scripts/s3-init.sh deploy/docker-compose.yml "$env_file"
      ;;
    backup) sh scripts/backup.sh "$env_file" "${2:-$HOME/bluemail-backups/nightly}" ;;
    ps) compose ps ;;
    logs) shift; compose logs --tail 200 "$@" ;;
    down) compose down ;;
    *) sed -n '2,8p' "$0" >&2; exit 2 ;;
  esac
}

main "$@"
