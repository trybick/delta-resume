#!/usr/bin/env bash
set -euo pipefail

echo "Checking credit_usage table..."
psql -d deltaresume -c "SELECT id, feature, status, plan, used_at FROM credit_usage ORDER BY used_at DESC LIMIT 5;" -x

echo ""
echo "Checking tailor_runs table (signed-in users only)..."
psql -d deltaresume -c "SELECT id, owner_key, company_name, created_at FROM tailor_runs ORDER BY created_at DESC LIMIT 5;" -x || echo "No tailor_runs (expected for guests)"

echo ""
echo "Checking saved_resumes table (signed-in users only)..."
psql -d deltaresume -c "SELECT id, name, created_at FROM saved_resumes ORDER BY created_at DESC LIMIT 3;" -x || echo "No saved_resumes (expected if none saved)"

echo ""
echo "✓ Database verification complete"
