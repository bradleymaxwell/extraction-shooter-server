-- One login role per service, each granted only the tables and statements that service runs. RDS only: run once as
-- the admin user (password in the extraction-shooter/postgres secret) after init.sql:
--
--   psql -f db/roles.sql
--
-- The roles have no password. Granting rds_iam makes them log in with RDS IAM authentication: a 15-minute token
-- signed with the instance role's credentials, which IAM allows each service to sign for its own role only
-- (rds-db:connect). Local dev doesn't run this (rds_iam only exists on RDS): the apps connect as the postgres
-- superuser there.
--
-- When a repository gains a new statement, grant what it needs here, or that service fails with "permission denied".

CREATE ROLE api LOGIN;
CREATE ROLE gamehost LOGIN;
GRANT rds_iam TO api, gamehost;

-- Only these roles (and the admin) may connect, and neither may create objects (PostgreSQL 15+ already denies CREATE
-- on the public schema to everyone but its owner).
REVOKE ALL ON DATABASE extraction_shooter FROM PUBLIC;
GRANT CONNECT ON DATABASE extraction_shooter TO api, gamehost;
GRANT USAGE ON SCHEMA public TO api, gamehost;

-- Api: stash reads and equips, new users' loadouts, inbox claims, queueing, the match queue worker and stale ticket
-- cleanup. DELETE on match_tickets cascades to match_ticket_players, which needs no DELETE grant of its own.
GRANT SELECT, INSERT, UPDATE ON stash_slots TO api;
-- Claiming locks the inbox rows (SELECT ... FOR UPDATE), which Postgres only allows with UPDATE on at least one
-- column; the Api never updates inbox rows, so it gets UPDATE on one column and nothing more.
GRANT SELECT, DELETE, UPDATE (user_id) ON inbox_items TO api;
GRANT SELECT, INSERT, UPDATE, DELETE ON match_tickets TO api;
GRANT SELECT, INSERT ON match_ticket_players TO api;

-- GameHost: load the players' equipped loadouts, apply match results (dead players lose their equipped items,
-- extracted players' backpacks go to their stash, overflow to their inbox), and delete the match's tickets at the end.
-- DELETE needs SELECT on the columns its WHERE clause reads.
GRANT SELECT, INSERT, DELETE ON stash_slots TO gamehost;
GRANT INSERT ON inbox_items TO gamehost;
GRANT SELECT, DELETE ON match_tickets TO gamehost;
