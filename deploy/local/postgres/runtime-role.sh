#!/bin/sh
# The API's runtime role (G3, whitebook W-70): it reads and writes rows, and nothing else. It can't create, alter or drop anything, and it
# reads the migration history without changing it. The migrator (the schema's owner, PGUSER) runs this after every migration: the
# postgres-access service in docker-compose.yml does, after platform-migrate. A schema a module added in that run is granted with the rest.
# Every statement is idempotent; the password is set on each run, so rotating it is: change POSTGRES_APP_PASSWORD, start the stack.
#   PGHOST, PGUSER, PGPASSWORD, PGDATABASE  the migrator's connection
#   RUNTIME_ROLE, RUNTIME_PASSWORD          the role the API connects as, and its password
set -eu
: "${RUNTIME_ROLE:?}" "${RUNTIME_PASSWORD:?}"
# The password goes through the environment (\getenv), never a command line.
psql -v ON_ERROR_STOP=1 -v role="$RUNTIME_ROLE" -q <<'SQL'
\getenv password RUNTIME_PASSWORD
SELECT format('CREATE ROLE %I', :'role') WHERE NOT EXISTS (SELECT FROM pg_roles WHERE rolname = :'role') \gexec
ALTER ROLE :"role" WITH LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS PASSWORD :'password';
\unset password

-- Rows in every schema of the database, now and later (a module's schema, a table a later migration adds).
SELECT format('GRANT USAGE ON SCHEMA %I TO %I', nspname, :'role'), format('GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA %I TO %I', nspname, :'role'),
       format('GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA %I TO %I', nspname, :'role')
  FROM pg_namespace WHERE nspname NOT LIKE 'pg\_%' AND nspname <> 'information_schema' \gexec
SELECT format('ALTER DEFAULT PRIVILEGES FOR ROLE %I GRANT USAGE ON SCHEMAS TO %I', current_user, :'role'),
       format('ALTER DEFAULT PRIVILEGES FOR ROLE %I GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO %I', current_user, :'role'),
       format('ALTER DEFAULT PRIVILEGES FOR ROLE %I GRANT USAGE, SELECT ON SEQUENCES TO %I', current_user, :'role') \gexec

-- The migration history: read (the API checks for pending migrations on start), never written.
SELECT format('REVOKE INSERT, UPDATE, DELETE, TRUNCATE ON %I.%I FROM %I', schemaname, tablename, :'role')
  FROM pg_tables WHERE tableowner = current_user AND tablename ILIKE '%migrations%history%' \gexec
SQL
echo "runtime role $RUNTIME_ROLE granted"
