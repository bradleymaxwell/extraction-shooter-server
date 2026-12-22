-- Runs once when the local Postgres container is first created (see compose.yaml), and on RDS when the
-- database stack is deployed (ExtractionShooter.Server.Lambda).

-- One row per occupied stash slot. The item columns match the simulation's Item (instance ID + config ID).
CREATE TABLE stash_slots (
    user_id          text    NOT NULL,
    slot             integer NOT NULL,
    item_instance_id uuid    NOT NULL UNIQUE,
    item_config_id   text    NOT NULL,
    is_equipped      boolean NOT NULL DEFAULT false,
    PRIMARY KEY (user_id, slot)
);

CREATE INDEX stash_slots_equipped_idx ON stash_slots (user_id) WHERE is_equipped;

-- A ticket is queued while match_id is null. Once matched it stays until the GameHost deletes it at match end.
CREATE TABLE match_tickets (
    id            uuid        PRIMARY KEY,
    map_id        text        NOT NULL,
    joined_at     timestamptz NOT NULL,
    loadout_score integer     NOT NULL,
    match_id      uuid        NULL,
    matched_at    timestamptz NULL
);

CREATE INDEX match_tickets_queued_by_time_idx ON match_tickets (map_id, joined_at) WHERE match_id IS NULL;
CREATE INDEX match_tickets_queued_by_score_idx ON match_tickets (map_id, loadout_score) WHERE match_id IS NULL;

-- user_id is the primary key, so a player can only be on one ticket (queued or in a match) at a time.
CREATE TABLE match_ticket_players (
    user_id   text PRIMARY KEY,
    ticket_id uuid NOT NULL REFERENCES match_tickets (id) ON DELETE CASCADE
);

CREATE INDEX match_ticket_players_ticket_idx ON match_ticket_players (ticket_id);

-- Items waiting to be claimed into the stash, e.g. extracted items that didn't fit in a full stash. Uncapped.
CREATE TABLE inbox_items (
    item_instance_id uuid PRIMARY KEY,
    user_id          text NOT NULL,
    item_config_id   text NOT NULL
);

CREATE INDEX inbox_items_user_idx ON inbox_items (user_id);
