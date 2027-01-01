#!/usr/bin/env bash
# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Optimal2 AB

# Local CI gate for Linux/WSL. Prefer the complete PowerShell 7 implementation.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"

if command -v pwsh >/dev/null 2>&1; then
  exec pwsh -NoProfile -File "$ROOT/scripts/local-ci.ps1" "$@"
fi

# Fallback without pwsh: tool check, Release build and TRX-tested test run.
if ! command -v dotnet >/dev/null 2>&1; then
  echo "dotnet saknas på PATH; installera SDK:n från global.json." >&2
  exit 1
fi

REQUIRED="$(sed -n 's/.*"version"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' global.json | sed -n '1p')"
if [[ -z "$REQUIRED" ]]; then
  echo "SDK-versionen i global.json kunde inte läsas." >&2
  exit 1
fi

START=$SECONDS
SELECTED="$(dotnet --version)"
REQ_MAJOR_MINOR="${REQUIRED%.*}"
REQ_PATCH="${REQUIRED##*.}"
SEL_MAJOR_MINOR="${SELECTED%.*}"
SEL_PATCH="${SELECTED##*.}"
if [[ "$REQ_MAJOR_MINOR" != "$SEL_MAJOR_MINOR" || ! "$SEL_PATCH" =~ ^[0-9]+$ || "$SEL_PATCH" -lt "$REQ_PATCH" ]]; then
  echo "global.json kräver .NET SDK $REQUIRED eller senare i samma feature band; vald SDK är $SELECTED." >&2
  exit 1
fi
echo "STEG 1 OK ($((SECONDS - START)) s): .NET SDK $SELECTED"

START=$SECONDS
dotnet build Vdo.slnx --configuration Release -warnaserror
echo "STEG 3 OK ($((SECONDS - START)) s): Release-bygge med varningar som fel"

START=$SECONDS
RESULTS="$ROOT/artifacts/local-ci/test-results"
mkdir -p "$RESULTS"
rm -f "$RESULTS"/*.trx
FILTERS=()
WITH_POSTGRES=0
WITH_SCOOTER=0
for arg in "$@"; do
  case "$arg" in
    -MedPostgres|--with-postgres) WITH_POSTGRES=1 ;;
    -MedScooterCoinSim|--with-scootercoin-sim) WITH_SCOOTER=1 ;;
    -Snabb|--snabb) ;;
    *) echo "Okänd växel utan pwsh: $arg" >&2; exit 2 ;;
  esac
done
if [[ "$WITH_POSTGRES" -eq 0 ]]; then FILTERS+=('KraverPostgres!=true'); fi
if [[ "$WITH_SCOOTER" -eq 0 ]]; then FILTERS+=('KraverScooterCoinSim!=true'); fi
TEST_ARGS=(test Vdo.slnx --configuration Release --no-build --results-directory "$RESULTS" --logger trx)
if [[ "${#FILTERS[@]}" -gt 0 ]]; then
  JOINED="$(IFS='&'; echo "${FILTERS[*]}")"
  TEST_ARGS+=(--filter "$JOINED")
fi

set +e
dotnet "${TEST_ARGS[@]}" 2>&1 | tee "$RESULTS/dotnet-test.log"
TEST_EXIT="${PIPESTATUS[0]}"
set -e
if [[ "$TEST_EXIT" -ne 0 ]]; then
  echo "dotnet test avslutades med slutkod $TEST_EXIT; en avbruten testvärd godkänns inte." >&2
  exit "$TEST_EXIT"
fi
if grep -Eiq 'test host process crashed|testhost.*(aborted|crash)|active test run was aborted|test run.*aborted' "$RESULTS/dotnet-test.log"; then
  echo "En testvärd avbröts eller kraschade." >&2
  exit 1
fi

shopt -s nullglob
TRX_FILES=("$RESULTS"/*.trx)
if [[ "${#TRX_FILES[@]}" -eq 0 ]]; then
  echo "Inga TRX-resultat skapades." >&2
  exit 1
fi
for trx in "${TRX_FILES[@]}"; do
  if ! grep -q 'ResultSummary outcome="Completed"' "$trx"; then
    echo "TRX saknar Completed: $trx" >&2
    exit 1
  fi
  COUNTERS="$(grep -o '<Counters[^>]*/>' "$trx" | sed -n '1p')"
  TOTAL="$(sed -n 's/.* total="\([0-9]*\)".*/\1/p' <<<"$COUNTERS")"
  EXECUTED="$(sed -n 's/.* executed="\([0-9]*\)".*/\1/p' <<<"$COUNTERS")"
  PASSED="$(sed -n 's/.* passed="\([0-9]*\)".*/\1/p' <<<"$COUNTERS")"
  FAILED="$(sed -n 's/.* failed="\([0-9]*\)".*/\1/p' <<<"$COUNTERS")"
  ABORTED="$(sed -n 's/.* aborted="\([0-9]*\)".*/\1/p' <<<"$COUNTERS")"
  SKIPPED=$((TOTAL - EXECUTED))
  if [[ "$ABORTED" -gt 0 ]]; then
    echo "TRX rapporterar avbrutna tester: $trx" >&2
    exit 1
  fi
  if [[ -z "$EXECUTED" || "$EXECUTED" -eq 0 ]]; then
    echo "Testassembly i $trx körde noll tester eller saknar räknare." >&2
    exit 1
  fi
  CODEBASE="$(grep -o 'codeBase="[^"]*"' "$trx" | sed -n '1s/codeBase="//;s/"$//p')"
  ASSEMBLY="$(basename "${CODEBASE:-$trx}")"
  ASSEMBLY="${ASSEMBLY%.*}"
  echo "TESTASSEMBLY $ASSEMBLY: körda=$EXECUTED, godkända=$PASSED, felaktiga=$FAILED, överhoppade=$SKIPPED"
done
if [[ "$WITH_POSTGRES" -eq 0 ]]; then echo "SVIT ÖVERHOPPAD: PostgreSQL (-MedPostgres saknas)."; fi
if [[ "$WITH_SCOOTER" -eq 0 ]]; then echo "SVIT ÖVERHOPPAD: ScooterCoin-simulator (-MedScooterCoinSim saknas)."; fi
echo "STEG 4 OK ($((SECONDS - START)) s): Tester med TRX"
echo "BASH-FALLBACK GODKÄND: steg 1, 3 och 4 körda; steg 2, 5 och 6 kräver pwsh."
