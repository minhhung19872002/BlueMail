#!/bin/sh
# New installation: writes deploy/.env with fresh secrets (if absent), builds images, initialises S3 and starts the stack.
# Sign-in is the shared BlueID's (docs/13): its operator registers BlueMail's client and resource and gives the values below.
# Usage:
#   BM_BLUEID_ISSUER=https://id.example.com/ BM_BLUEID_RESOURCE=https://api.mail.example.com \
#   BM_BLUEID_PORTAL=https://id.example.com/portal BM_BLUEID_KEY_FILE=/etc/bluemail/bluemail.key.pem \
#   GITHUB_PACKAGES_TOKEN=... scripts/install.sh <web-host> <mail-host> <tls: internal|email>
# BM_PLATFORM_DOMAIN is the domain of the mail host names (mail host mx.example.com -> smtp./imap./mta-sts.example.com).
# BM_PLATFORM_TENANT_DOMAIN (optional): the platform tenant's own domain, default platform.<that domain>. It must not be a
# domain a customer tenant gets from BlueID: domains are unique in BlueMail (docs/14).
set -eu

rand_b64() { openssl rand -base64 "$1" | tr -d '\n'; }
rand_hex() { openssl rand -hex "$1"; }

main() {
  if [ "$#" -ne 3 ]; then
    echo "usage: BM_BLUEID_ISSUER=… BM_BLUEID_RESOURCE=… BM_BLUEID_PORTAL=… BM_BLUEID_KEY_FILE=… $0 <web-host> <mail-host> <tls: internal|email>" >&2
    exit 2
  fi
  : "${BM_BLUEID_ISSUER:?BM_BLUEID_ISSUER is required (from the BlueID operator)}"
  : "${BM_BLUEID_RESOURCE:?BM_BLUEID_RESOURCE is required (BlueMail's resource at BlueID)}"
  : "${BM_BLUEID_PORTAL:?BM_BLUEID_PORTAL is required (the BlueID portal URL)}"
  : "${BM_BLUEID_KEY_FILE:?BM_BLUEID_KEY_FILE is required (BlueMail's client private key on this host)}"
  [ -r "$BM_BLUEID_KEY_FILE" ] || { echo "cannot read $BM_BLUEID_KEY_FILE" >&2; exit 2; }
  env_file=deploy/.env
  version=$(git rev-parse --short HEAD 2>/dev/null || date +%Y%m%d%H%M)
  if [ ! -f "$env_file" ]; then
    umask 077
    cat > "$env_file" <<EOF
BM_VERSION=$version
BM_WEB_HOST=$1
BM_MAIL_HOSTNAME=$2
BM_TLS=$3
BM_DB_USER=bluemail
BM_DB_PASSWORD=$(rand_hex 24)
BM_VALKEY_PASSWORD=$(rand_hex 24)
BM_MASTER_KEY=$(rand_b64 32)
BM_BLUEID_ISSUER=$BM_BLUEID_ISSUER
BM_BLUEID_RESOURCE=$BM_BLUEID_RESOURCE
BM_BLUEID_PORTAL=$BM_BLUEID_PORTAL
BM_BLUEID_KEY_FILE=$BM_BLUEID_KEY_FILE
BM_S3_RPC_SECRET=$(rand_hex 32)
BM_S3_ADMIN_TOKEN=$(rand_hex 24)
BM_S3_ACCESS_KEY=GK$(rand_hex 12)
BM_S3_SECRET_KEY=$(rand_hex 32)
BM_TRUSTED_PROXIES=10.0.0.0/8,172.16.0.0/12,192.168.0.0/16
BM_PLATFORM_DOMAIN=${2#*.}
BM_PLATFORM_TENANT_DOMAIN=${BM_PLATFORM_TENANT_DOMAIN:-platform.${2#*.}}
EOF
    echo "Wrote $env_file. Platform administrators are BlueID people with the role Mail.PlatformAdmin (docs/13 R8)."
    echo "Back up BM_MASTER_KEY offline: without it stored mail cannot be decrypted."
  fi

  compose="docker compose -f deploy/docker-compose.yml --env-file $env_file"
  $compose build
  $compose up -d postgres valkey s3
  sh scripts/s3-init.sh deploy/docker-compose.yml "$env_file"
  $compose up -d
  echo "BlueMail is starting: https://$1"
}

main "$@"
