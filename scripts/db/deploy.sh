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
for f in $(ls "$DIR"/StoredProcedures/*.sql | sort); do run "$f"; done

# A procedure that names a table or a procedure that does not exist is created without complaint
# (deferred name resolution) and fails only when called, so list any such reference now.
$SQLCMD -b -I -d "$DB" -h -1 -W -Q "
SET NOCOUNT ON;
SELECT CONCAT(OBJECT_NAME(d.referencing_id), ' -> ', d.referenced_entity_name)
FROM sys.sql_expression_dependencies d
WHERE d.referenced_id IS NULL AND d.referenced_database_name IS NULL AND d.is_ambiguous = 0
  AND d.referenced_entity_name NOT LIKE '#%' AND d.referenced_entity_name NOT IN ('inserted', 'deleted')
  AND OBJECT_ID(QUOTENAME(ISNULL(d.referenced_schema_name, 'dbo')) + '.' + QUOTENAME(d.referenced_entity_name)) IS NULL
  AND TYPE_ID(d.referenced_entity_name) IS NULL;
IF @@ROWCOUNT > 0 THROW 50000, 'Some procedures refer to objects that do not exist (listed above).', 1;"

$SQLCMD -d "$DB" -h -1 -W -Q "SET NOCOUNT ON; SELECT CONCAT((SELECT COUNT(*) FROM sys.tables), ' tables, ',
  (SELECT COUNT(*) FROM sys.procedures), ' procedures, ', (SELECT COUNT(*) FROM sys.objects WHERE type IN ('FN','IF','TF')), ' functions');"
