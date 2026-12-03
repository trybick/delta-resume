#!/usr/bin/env bash
set -euo pipefail

echo "Checking backend..."
if curl -sf http://localhost:5100/api/health | grep -q '"status":"healthy"'; then
  echo "✓ Backend is healthy"
else
  echo "✗ Backend is not responding"
  exit 1
fi

echo "Checking frontend..."
if curl -sf -o /dev/null -w "%{http_code}" http://localhost:5200 | grep -q '^200$'; then
  echo "✓ Frontend is serving"
else
  echo "✗ Frontend is not responding"
  exit 1
fi

echo "Checking database..."
if psql -d deltaresume -c "\dt" 2>/dev/null | grep -q credit_usage; then
  echo "✓ Database is accessible"
else
  echo "✗ Database is not accessible or tables missing"
  exit 1
fi

echo "Checking Anthropic key..."
if [ -n "${ANTHROPIC_API_KEY:-}" ]; then
  echo "✓ ANTHROPIC_API_KEY is set"
else
  echo "✗ ANTHROPIC_API_KEY is missing"
  exit 1
fi

echo ""
echo "All health checks passed ✓"
