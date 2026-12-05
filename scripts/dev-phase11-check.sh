#!/bin/sh
# Phase 11 acceptance check (PROMPT section 13): BlueMail.Submission and BlueMail.Imap with independent clients -
# Python's imaplib/smtplib (scripted checks) and Dovecot's imaptest (compliance suite).
# Requires the dev stack with submission, imap, outbound and doitac running on current code
#   docker compose -f deploy/docker-compose.dev.yml --env-file deploy/.env.dev up -d --build mx outbound submission imap
# and the imaptest scripts downloaded once into tests/interop/out/imaptest (see docs/06, Phase 11).
set -eu

main() {
  compose="docker compose -f deploy/docker-compose.dev.yml --env-file deploy/.env.dev"
  sql() {
    MSYS_NO_PATHCONV=1 $compose exec -T postgres psql -U bluemail -d bluemail_blueid -v ON_ERROR_STOP=1 -tAc "$1"
  }

  # Mail programs sign in with BlueID app passwords (docs/13 3.5). Create them in the BlueID portal (Sign-in and security, app
  # BlueMail) and keep them outside the repository, e.g. in D:/Source/_dev/bluemail-dev-app-passwords.env:
  #   BM_DEV_APP_PASSWORD (admin@bluemail.test), BM_DEV_IMAPTEST_APP_PASSWORD (aarav.kim@bluemail.test, imaptest's mailbox).
  : "${BM_DEV_APP_PASSWORD:?set BM_DEV_APP_PASSWORD (a BlueID app password of admin@bluemail.test)}"
  user=admin@bluemail.test
  imaptest_user=aarav.kim@bluemail.test

  fail=0
  # The BlueID dev gives doitac.test (the outside partner here) to Acme (docs/13 R9): Acme's administrator marks it shared with
  # another mail system, so mail to it goes out to the partner's Postfix (docs/00 D39).
  sql "update tenant.domains set mail_routing = 'INTERNAL_RELAY' where domain = 'doitac.test' and mail_routing <> 'INTERNAL_RELAY'" >/dev/null
  MSYS_NO_PATHCONV=1 $compose exec -T tools python /work/tests/interop/imap_submission_checks.py "$user" "${BM_BLUEID_SAMPLE_PASSWORD:-Sample-User-Pass-2026}" "$BM_DEV_APP_PASSWORD" || fail=1

  tests="tests/interop/out/imaptest/imaptest-main/src/tests"
  if [ -d "$tests" ] && [ -z "${BM_DEV_IMAPTEST_APP_PASSWORD:-}" ]; then
    echo "FAIL imaptest: set BM_DEV_IMAPTEST_APP_PASSWORD (a BlueID app password of $imaptest_user, docs/06 Phase 11)"
    fail=1
  elif [ -d "$tests" ]; then
    root=$(pwd -W 2>/dev/null || pwd)
    # The portal shows app passwords in groups of four; BlueID ignores spaces and dashes, imaptest needs one word.
    BM_DEV_IMAPTEST_APP_PASSWORD=$(printf %s "$BM_DEV_IMAPTEST_APP_PASSWORD" | tr -d ' -')
    out=$(MSYS_NO_PATHCONV=1 $compose --profile imap-compliance run --rm -v "$root/$tests:/tests:ro" imaptest \
      host=imap.bluemail.test port=993 ssl=any-cert user=$imaptest_user pass=$BM_DEV_IMAPTEST_APP_PASSWORD test=/tests 2>&1 | tail -3)
    echo "$out"
    echo "$out" | grep -q "base protocol: 0/" && echo "PASS imaptest base protocol" || { echo "FAIL imaptest base protocol"; fail=1; }
  else
    echo "SKIP imaptest (download the scripts first, docs/06 Phase 11)"
  fi

  [ "$fail" -eq 0 ] && echo "Phase 11 check: all passed" || { echo "Phase 11 check: FAILED"; exit 1; }
}

main "$@"
