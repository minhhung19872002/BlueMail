#!/bin/sh
# Backup of a BlueMail installation (PROMPT 8.4, docs/03): PostgreSQL (pg_dump, custom format) then the S3 buckets
# (rclone sync, content unchanged - mail objects stay encrypted with the tenant keys). Keeps the newest BM_BACKUP_KEEP
# backups (default 7) under the target directory.
#   scripts/backup.sh [env-file] [target-dir]          (defaults: deploy/.env, ./backups)
# Order matters: the database first, then objects. An object is deleted only long after no row points to it
# (docs/00 D22), so every object a dumped row refers to is still there when the buckets are copied.
# BM_MASTER_KEY is NOT in the backup: keep a copy of deploy/.env offline, without it no mail can be decrypted.
set -eu
# The dump holds mail metadata and contacts in clear: only the owner reads it, wherever the target is (shared servers, BUG-248).
umask 077

RCLONE_IMAGE="rclone/rclone:1.71.2"
BUCKETS="bm-messages bm-attachments-large bm-exports"

main() {
  env_file="${1:-deploy/.env}"
  root="${2:-backups}"
  keep="${BM_BACKUP_KEEP:-$(grep '^BM_BACKUP_KEEP=' "$env_file" | cut -d= -f2-)}"
  keep="${keep:-7}"
  compose="docker compose -f ${BM_COMPOSE_FILE:-deploy/docker-compose.yml} --env-file $env_file"
  value() { grep "^$1=" "$env_file" | cut -d= -f2-; }
  abs() { (cd "$1" && (pwd -W 2>/dev/null || pwd)); } # Windows path under Git Bash for docker -v

  stamp=$(date -u +%Y%m%dT%H%M%SZ)
  dir="$root/$stamp"
  mkdir -p "$dir/s3"
  chmod 700 "$root" "$dir"
  started=$(date +%s)

  echo "1/3 PostgreSQL -> $dir/bluemail.dump"
  # The end of what `docker exec` writes can be missing while it answers 0 (a busy machine), and a dump without its end cannot be
  # restored. Read to the end here (--list reads only the beginning), and written again when it is cut (BUG-736).
  tries=0
  until MSYS_NO_PATHCONV=1 $compose exec -T postgres pg_dump -U "$(value BM_DB_USER)" -d bluemail -Fc -Z 6 > "$dir/bluemail.dump.partial" \
    && [ -s "$dir/bluemail.dump.partial" ] \
    && MSYS_NO_PATHCONV=1 $compose exec -T postgres pg_restore -f /dev/null < "$dir/bluemail.dump.partial"; do
    tries=$((tries + 1))
    if [ "$tries" -ge 3 ]; then
      rm -rf "$dir"
      echo "no readable database dump after $tries tries; earlier backups are kept" >&2
      exit 1
    fi
    echo "the dump cannot be read to its end, trying again" >&2
  done
  mv "$dir/bluemail.dump.partial" "$dir/bluemail.dump"

  echo "2/3 S3 buckets -> $dir/s3"
  # The S3 keys go to rclone in a file only the owner reads, never on a command line (`ps` shows those to everyone, BUG-421).
  rclone_env=$(mktemp)
  trap 'rm -f "$rclone_env"' EXIT
  trap 'exit 1' HUP INT TERM # sh runs the EXIT trap only on a normal exit
  {
    echo "RCLONE_CONFIG_BM_TYPE=s3"; echo "RCLONE_CONFIG_BM_PROVIDER=Other"; echo "RCLONE_CONFIG_BM_ENDPOINT=http://s3:3900"
    echo "RCLONE_CONFIG_BM_REGION=garage"; echo "RCLONE_CONFIG_BM_ACCESS_KEY_ID=$(value BM_S3_ACCESS_KEY)"
    echo "RCLONE_CONFIG_BM_SECRET_ACCESS_KEY=$(value BM_S3_SECRET_KEY)"
  } > "$rclone_env"
  network=$($compose ps -q s3 | xargs docker inspect -f '{{range $k, $v := .NetworkSettings.Networks}}{{$k}}{{end}}' | head -1)
  for bucket in $BUCKETS; do
    MSYS_NO_PATHCONV=1 docker run --rm --network "$network" -v "$(abs "$dir/s3"):/backup" \
      --env-file "$(abs "$(dirname "$rclone_env")")/$(basename "$rclone_env")" \
      "$RCLONE_IMAGE" sync "bm:$bucket" "/backup/$bucket" --fast-list --transfers 16 --checkers 32
  done

  echo "3/3 manifest"
  {
    echo "created=$stamp"
    echo "version=$(value BM_VERSION)"
    echo "seconds=$(( $(date +%s) - started ))"
    echo "dump_bytes=$(wc -c < "$dir/bluemail.dump" | tr -d ' ')"
    for bucket in $BUCKETS; do
      echo "objects_$bucket=$(find "$dir/s3/$bucket" -type f 2>/dev/null | wc -l | tr -d ' ')"
    done
  } > "$dir/manifest.txt.partial"
  mv "$dir/manifest.txt.partial" "$dir/manifest.txt"
  cat "$dir/manifest.txt"

  # Retention: keep the newest $keep complete backups (the manifest is written last). One that failed halfway counted as well, and
  # a few of them pushed the good ones out (BUG-736). Other folders are not ours.
  ls -1d "$root"/[0-9]*T[0-9]*Z/manifest.txt 2>/dev/null | sed 's|/manifest.txt$||' | sort -r | tail -n +"$((keep + 1))" | while read -r old; do
    echo "removing old backup $old"
    rm -rf "$old"
  done
  # What failed runs left takes room too; a day old, so never one that is running now.
  find "$root" -mindepth 1 -maxdepth 1 -type d -name '[0-9]*T[0-9]*Z' -mmin +1440 ! -exec test -e '{}/manifest.txt' ';' -exec rm -rf '{}' +
}

main "$@"
