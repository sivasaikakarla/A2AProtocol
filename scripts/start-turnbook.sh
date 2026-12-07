#!/bin/sh
# Start the browser application with a persistent database and local secrets.
set -eu
cd "$(dirname "$0")/.."
umask 077
if [ ! -f .env.turnbook ]; then
    tmpfile=$(mktemp .env.turnbook.XXXXXX)
    trap 'rm -f "$tmpfile"' EXIT
    db_secret=$(openssl rand -hex 32)
    provision_secret=$(openssl rand -hex 32)
    {
        echo "TURNBOOK_ADMIN_PASSWORD=$(openssl rand -hex 32)"
        echo "WORKSPACE_DB_PASSWORD=$db_secret"
        echo "WORKSPACE_PROVISION_KEY=$provision_secret"
    } > "$tmpfile"
    # A concurrent launch may have created the secrets first.
    ln "$tmpfile" .env.turnbook || test -f .env.turnbook
fi
docker compose --env-file .env.turnbook up -d --build
echo "Open ${PUBLIC_BASE_URL:-http://localhost:${WORKSPACE_PORT:-8080}} in your browser."
