#!/usr/bin/env bash
set -euo pipefail

# One-command Linux Cloud VPS deployment script for Voyager Remote Access
# Requirements: Docker & Docker Compose v2, ports 80/tcp, 443/tcp, 51821/udp open.

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$SCRIPT_DIR"

if [ ! -f .env ]; then
  echo "Creating .env from .env.example with generated random secrets..."
  cp .env.example .env
  JWT_KEY=$(openssl rand -hex 32)
  RELAY_KEY=$(openssl rand -hex 24)
  PG_PASS=$(openssl rand -hex 16)
  sed -i "s|ReplaceWithAtLeast64RandomCharactersForProductionJwtSigning|$JWT_KEY|g" .env
  sed -i "s|ReplaceWithStrongHmacSecretSharedBetweenApiAndRelay|$RELAY_KEY|g" .env
  sed -i "s|ReplaceWithStrongPostgresPassword|$PG_PASS|g" .env
  echo "Edit $SCRIPT_DIR/.env to set VOYAGER_DOMAIN before re-running if using a custom domain."
fi

docker compose up -d --build
echo "Voyager Cloud Stack is running. Check health: docker compose ps"
