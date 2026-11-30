#!/bin/sh
# Run a BlueMail .NET process on the host against the dev containers.
# Usage: scripts/dev-run.sh api|imap|identity   (vite: cd web && npm run dev). api/imap need BM_BLUEID_KEY_FILE and BM_BLUEID_CA_FILE (docs/04).
set -eu
main() {
  set -a
  . ./deploy/.env.dev
  set +a
  export ASPNETCORE_ENVIRONMENT=Development
  # dotnet run starts the app in the project directory: make repository paths absolute (pwd -W: Windows path in Git Bash).
  root=$(pwd -W 2>/dev/null || pwd)
  export BM_DEV_DKIM_DIR="$root/deploy/dev/dkim"
  export BM_IMPORT_TRUSTED_CERTS="$root/deploy/dev/postfix/tls/cert.pem"
  # Host-run processes ask the dev CoreDNS through its published port (domain wizard checks).
  export BM_DNS_SERVERS="${BM_DNS_SERVERS_HOST:-127.0.0.1:55353}"
  # Sign-in is the shared BlueID dev's (docs/04 "Môi trường dev với BlueID", docs/13). Database bluemail_blueid: people are keyed by
  # BlueID's sub there. The key and the Caddy CA stay outside the repository. "identity" only migrates and seeds the old sample
  # database (bluemail) until docs/13 B6.
  if [ "$1" != identity ]; then
    export BM_DB_CONNECTION="${BM_BLUEID_DB_CONNECTION:-Host=localhost;Port=55432;Database=bluemail_blueid;Username=bluemail;Password=bluemail-dev}"
    export BM_BLUEID_ISSUER="${BM_BLUEID_ISSUER:-https://id.blue.test:54443/}"
    export BM_BLUEID_RESOURCE="${BM_BLUEID_RESOURCE:-https://api.mail.blue.test}"
    export BM_BLUEID_KEY_FILE="${BM_BLUEID_KEY_FILE:?set BM_BLUEID_KEY_FILE to bluemail.key.pem (outside this repository)}"
    export BM_BLUEID_CA_FILE="${BM_BLUEID_CA_FILE:?set BM_BLUEID_CA_FILE to the BlueID dev Caddy root certificate}"
    export BM_BLUEID_DEV_HOSTS="${BM_BLUEID_DEV_HOSTS:-id.blue.test=127.0.0.1}"
  fi
  case "$1" in
    identity) export ASPNETCORE_URLS=http://localhost:5070; exec dotnet run --no-launch-profile --project src/BlueMail.Identity ;;
    api) export ASPNETCORE_URLS=http://localhost:5080; exec dotnet run --no-launch-profile --project src/BlueMail.Api ;;
    # IMAP on the host (e2e against a fresh build without rebuilding the image): 56143 STARTTLS, 56993 TLS.
    imap)
      export BM_IMAP_PORT="${BM_IMAP_PORT:-56143}" BM_IMAPS_PORT="${BM_IMAPS_PORT:-56993}" BM_HEALTH_PORT="${BM_HEALTH_PORT:-56080}"
      export BM_TLS_CERT="$root/deploy/dev/tls/cert.pem" BM_TLS_KEY="$root/deploy/dev/tls/key.pem" BM_IMAP_HOSTNAME=imap.bluemail.test
      exec dotnet run --no-launch-profile --project src/BlueMail.Imap ;;
    *) echo "usage: $0 api|imap|identity" >&2; exit 2 ;;
  esac
}
main "$@"
