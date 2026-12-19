-- 10k queued tickets, inserted atomically so one worker tick sees all of them.
WITH t AS MATERIALIZED (
    SELECT gen_random_uuid() AS id,
           1 + floor(random() * 3)::int AS size,
           (random() * random() * 1600)::int AS score,
           now() - random() * interval '30 seconds' AS joined
    FROM generate_series(1, 10000)
), tickets AS (
    INSERT INTO match_tickets (id, map_id, joined_at, loadout_score)
    SELECT id, 'summoners_rift', joined, score FROM t
)
INSERT INTO match_ticket_players (user_id, ticket_id)
SELECT 'burst-' || t.id || '-' || g, t.id FROM t, generate_series(1, t.size) AS g;
