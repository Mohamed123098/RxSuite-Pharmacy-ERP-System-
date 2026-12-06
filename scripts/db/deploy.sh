#!/usr/bin/env bash
# Creates the RxSuite database and runs every script in order: schema, seed, then each stored
# procedure file (01_ ... 16_). Stops at the first error.
#
# Usage: SQLCMD="sqlcmd -S localhost -U sa -P <password> -C" scripts/db/deploy.sh [database] [scripts folder]
set -euo pipefail
DB="${1:-RxSuite}"
DIR="${2:-$(dirname "$0")/../../database}"
SQLCMD="${SQLCMD:-sqlcmd -S localhost -E -C}"

run() { echo "-> $1"; $SQLCMD -b -I -d "$DB" -i "$1"; }

$SQLCMD -b -Q "IF DB_ID(N'$DB') IS NULL CREATE DATABASE [$DB];"
run "$DIR/001_Schema.sql"
run "$DIR/002_Seed.sql"
# Procedure files do not depend on each other's success, so run them all and report every error at once.
failed=0
for f in $(ls "$DIR"/StoredProcedures/*.sql | sort); do
  echo "-> $f"
  out=$($SQLCMD -I -d "$DB" -i "$f" 2>&1) || failed=1
  [[ -n "$out" ]] && echo "$out"
  grep -qE "^Msg [0-9]+, Level (1[1-9]|2[0-5])" <<< "$out" && failed=1
done
[[ $failed -eq 0 ]] || { echo "Some stored procedures failed (see Msg lines above)."; exit 1; }

# A procedure that names a table or a procedure that does not exist is created without complaint
# (deferred name resolution) and fails only when called, so list any such reference now. Every object
# is written as dbo.<name> in these scripts, so only schema-qualified names are checked: an unqualified
# name is an alias or a CTE (SQL Server lists those too when a statement uses a temp table).
$SQLCMD -b -I -d "$DB" -h -1 -W -Q "
SET NOCOUNT ON;
SELECT CONCAT(OBJECT_NAME(d.referencing_id), ' -> ', d.referenced_entity_name)
FROM sys.sql_expression_dependencies d
WHERE d.referenced_id IS NULL AND d.referenced_database_name IS NULL AND d.referenced_schema_name IS NOT NULL AND d.is_ambiguous = 0
  AND OBJECT_ID(QUOTENAME(d.referenced_schema_name) + '.' + QUOTENAME(d.referenced_entity_name)) IS NULL
  AND TYPE_ID(d.referenced_entity_name) IS NULL;
IF @@ROWCOUNT > 0 THROW 50000, 'Some procedures refer to objects that do not exist (listed above).', 1;"

$SQLCMD -d "$DB" -h -1 -W -Q "SET NOCOUNT ON; SELECT CONCAT((SELECT COUNT(*) FROM sys.tables), ' tables, ',
  (SELECT COUNT(*) FROM sys.procedures), ' procedures, ', (SELECT COUNT(*) FROM sys.objects WHERE type IN ('FN','IF','TF')), ' functions');"
