#!/bin/sh
# Run a BlueMail .NET process on the host against the dev containers.
# Usage: scripts/dev-run.sh identity|api   (vite: cd web && npm run dev)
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
  # Sign-in through the shared BlueID dev (docs/04 "Môi trường dev với BlueID", docs/13): BM_IDENTITY=blueid sh scripts/dev-run.sh api.
  # Its own database (people are keyed by BlueID's sub there); the key and the Caddy CA stay outside the repository.
  if [ "${BM_IDENTITY:-embedded}" = blueid ]; then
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
    # IMAP on the host (mainly for BM_IDENTITY=blueid, whose database the compose imap does not use): 56143 STARTTLS, 56993 TLS.
    imap)
      export BM_IMAP_PORT="${BM_IMAP_PORT:-56143}" BM_IMAPS_PORT="${BM_IMAPS_PORT:-56993}" BM_HEALTH_PORT="${BM_HEALTH_PORT:-56080}"
      export BM_TLS_CERT="$root/deploy/dev/tls/cert.pem" BM_TLS_KEY="$root/deploy/dev/tls/key.pem" BM_IMAP_HOSTNAME=imap.bluemail.test
      exec dotnet run --no-launch-profile --project src/BlueMail.Imap ;;
    *) echo "usage: $0 identity|api|imap" >&2; exit 2 ;;
  esac
}
main "$@"
