#!/bin/sh
# backup.sh and restore.sh against a docker that is only a script (BUG-736): no container is started or touched.
#   sh tests/scripts/backup_test.sh
set -u
here=$(cd "$(dirname "$0")/../.." && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/bin"
cat > "$work/bin/docker" <<'STUB'
#!/bin/sh
# A dump is whole when it ends with END; $CUT says how many times in a row it comes out cut.
echo "$*" >> "$WORK/calls"
case "$*" in
  *pg_dump*)
    n=$(cat "$WORK/cut" 2>/dev/null || echo 0)
    if [ "$n" -gt 0 ]; then echo $((n - 1)) > "$WORK/cut"; echo "PGDMP"; else echo "PGDMP END"; fi ;;
  *"pg_restore -f /dev/null"*) grep -q END ;;
  *pg_restore*) cat > /dev/null ;;
  *"config --services"*) printf 'api\nworker\npostgres\n' ;;
  *"ps -q s3"*) echo s3id ;;
  *inspect*) echo net ;;
esac
STUB
chmod +x "$work/bin/docker"
export WORK="$work" PATH="$work/bin:$PATH"
printf 'BM_DB_USER=u\nBM_S3_ACCESS_KEY=a\nBM_S3_SECRET_KEY=s\nBM_VERSION=1\n' > "$work/env"
failed=0
check() { if eval "$2"; then echo "ok   $1"; else echo "FAIL $1"; failed=1; fi; }
backup() { rm -f "$work/calls"; echo "$1" > "$work/cut"; BM_BACKUP_KEEP=2 sh "$here/scripts/backup.sh" "$work/env" "$work/b" > "$work/log" 2>&1; }

mkdir -p "$work/b/20260101T000000Z" "$work/b/20260102T000000Z" "$work/b/20260103T000000Z" "$work/b/20260104T000000Z" "$work/b/final-copy"
for d in 20260101 20260102; do echo x > "$work/b/${d}T000000Z/manifest.txt"; done # 03 and 04 failed halfway

touch -d '3 days ago' "$work/b/20260103T000000Z" "$work/b/20260102T000000Z" "$work/b/final-copy"

backup 9; code=$?
check "a dump that stays cut fails the backup" '[ $code -ne 0 ]'
check "and leaves the good backups" '[ -d "$work/b/20260101T000000Z" ] && [ -d "$work/b/20260102T000000Z" ]'
check "and nothing that looks like a backup" '[ "$(ls -d "$work"/b/*/bluemail.dump 2>/dev/null | wc -l)" -eq 0 ]'
backup 1; code=$?
check "a dump cut once is written again" '[ $code -eq 0 ] && grep -q END "$work"/b/*/bluemail.dump'
check "keeps the newest complete ones" '[ ! -d "$work/b/20260101T000000Z" ] && [ -d "$work/b/20260102T000000Z" ]'
check "clears what an old failed run left, not one of today" '[ ! -d "$work/b/20260103T000000Z" ] && [ -d "$work/b/20260104T000000Z" ]'
check "keeps folders that are not backups" '[ -d "$work/b/final-copy" ]'

restore() { rm -f "$work/calls"; BM_RESTORE_CONFIRM=replace-all-data sh "$here/scripts/restore.sh" "$1" "$work/env" > "$work/log" 2>&1; }
mkdir -p "$work/cutdump" "$work/good"; echo PGDMP > "$work/cutdump/bluemail.dump"; echo "PGDMP END" > "$work/good/bluemail.dump"
restore "$work/cutdump"; code=$?
check "a damaged dump is refused before anything is stopped or dropped" '[ $code -ne 0 ] && ! grep -q "stop \|DROP" "$work/calls"'
restore "$work/good"; code=$?
check "a good one is restored" '[ $code -eq 0 ] && grep -q DROP "$work/calls" && grep -q "stop api worker" "$work/calls"'
check "and mail programs and offline copies are told that the numbers start anew (BUG-1033)" 'tail -n +"$(grep -n "exit-on-error" "$work/calls" | cut -d: -f1)" "$work/calls" | grep -q "psql -q -U u -d bluemail"'
exit $failed
