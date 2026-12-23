import http from 'k6/http';
import { check, fail, sleep } from 'k6';
import exec from 'k6/execution';
import { Counter, Trend } from 'k6/metrics';
import * as api from './lib/api.js';
import { pickClaims, pickEquips, rollPartySize } from './lib/choices.js';

const POLL_INTERVAL_SECONDS = 2;
// A match always runs for 30s (MatchSimulator.MatchLength). The leader sees it start up to one poll late, so this is
// the earliest it can be over.
const MATCH_WAIT_SECONDS = 30 - POLL_INTERVAL_SECONDS;
// A match lasts ~30s; if its GameHost dies, the Api's stale-ticket cleanup frees the players after 2 min (checked every
// 30s). Being in a match longer than this means the players were never freed. Time in the queue is capped by the
// server: a party not matched within 30s is taken out of the queue (counted in queue_timeouts).
const IN_MATCH_TIMEOUT_MS = 4 * 60 * 1000;
const RAMP = __ENV.RAMP || '2m';
const HOLD = __ENV.HOLD || '10m';
// Optional second step, after HOLD: ramp on to PEAK_PARTIES and hold that too.
const PEAK_STAGES = __ENV.PEAK_PARTIES
  ? [
      { duration: __ENV.PEAK_RAMP || '5m', target: Number(__ENV.PEAK_PARTIES) },
      { duration: __ENV.PEAK_HOLD || '10m', target: Number(__ENV.PEAK_PARTIES) },
    ]
  : [];
// Parties stop queueing once the ramp-down starts: with fewer parties left, the last ones queued can't fill a match.
const STOP_QUEUEING_AFTER_MS = [RAMP, HOLD, ...PEAK_STAGES.map((stage) => stage.duration)]
  .reduce((total, duration) => total + parseDurationMs(duration), 0);

const matchmakingWait = new Trend('matchmaking_wait', true); // queued -> in a match
const matchCycle = new Trend('match_cycle', true); // queued -> free again (match settled)
const itemsClaimed = new Counter('items_claimed');
const equips = new Counter('equips');
// Players created. A party plays for the whole test, so at full size this is the number of concurrent players.
const players = new Counter('players');
const matchTimeouts = new Counter('match_timeouts'); // in a match for longer than IN_MATCH_TIMEOUT_MS
const queueTimeouts = new Counter('queue_timeouts'); // taken out of the queue by the server without a match
// The party is only sent to claim, equip or queue once the status says idle, so a 409 there is unexpected.
const unexpectedConflicts = new Counter('unexpected_conflicts');

export const options = {
  scenarios: {
    parties: {
      executor: 'ramping-vus',
      startVUs: 0,
      stages: [
        { duration: RAMP, target: Number(__ENV.PARTIES || 50) },
        { duration: HOLD, target: Number(__ENV.PARTIES || 50) },
        ...PEAK_STAGES,
        { duration: '1m', target: 0 },
      ],
      // Let parties in a match finish their cycle rather than cutting them off mid-match.
      gracefulRampDown: '5m',
      gracefulStop: '5m',
    },
  },
  thresholds: {
    http_req_failed: ['rate<0.01'],
    ...Object.fromEntries(api.ENDPOINTS.map((name) => [`http_req_duration{name:${name}}`, ['p(95)<300']])),
    matchmaking_wait: ['p(95)<30000'],
    match_timeouts: ['count==0'],
    unexpected_conflicts: ['count==0'],
  },
};

// A 409 is a valid answer (e.g. already queued), not a server failure.
http.setResponseCallback(http.expectedStatuses(200, 409));

/** Fetches the item manifest once and shares it with every VU. */
export async function setup() {
  const response = await api.getItems();
  if (response.status !== 200) {
    fail(`GET /items returned ${response.status}`);
  }

  const itemsById = {};
  for (const item of response.json()) {
    itemsById[item.id] = { slot: item.slot, gearScore: item.gearScore };
  }
  return { itemsById };
}

// Module-level state is per VU: each VU plays one party for the whole test. party[0] is the leader.
let party = null;

export default async function (data) {
  if (exec.instance.currentTestRunDuration >= STOP_QUEUEING_AFTER_MS) {
    sleep(5);
    return;
  }

  if (party === null) {
    party = await createParty();
  }

  // Every player gets ready on their own, at the same time; the leader queues once they all are.
  await Promise.all(party.map((userId) => getReady(userId, data.itemsById)));
  await playMatch();
  sleep(1 + Math.random() * 4);
}

function createParty() {
  return Promise.all(Array.from({ length: rollPartySize() }, createPlayer));
}

async function createPlayer() {
  const response = await api.createUser();
  if (!check(response, { 'user created': (r) => r.status === 200 })) {
    fail(`POST /user returned ${response.status}`);
  }
  players.add(1);
  return response.json('userId');
}

async function getReady(userId, itemsById) {
  await claimBestInboxItems(userId, itemsById);
  await equipBestLoadout(userId, itemsById);
}

async function claimBestInboxItems(userId, itemsById) {
  const inboxItems = (await api.getInbox(userId)).json('items');
  if (inboxItems.length === 0) {
    return;
  }

  const stashSlots = (await api.getStash(userId)).json('slots');
  const itemInstanceIds = pickClaims(inboxItems, stashSlots, itemsById);
  if (itemInstanceIds.length === 0) {
    return; // stash full
  }

  const response = await api.claimInbox(userId, itemInstanceIds);
  if (expectOk(response, 'claim')) {
    itemsClaimed.add(response.json('claimedItems').length);
  }
}

async function equipBestLoadout(userId, itemsById) {
  const stashSlots = (await api.getStash(userId)).json('slots');
  for (const slot of pickEquips(stashSlots, itemsById)) {
    if (expectOk(await api.equip(userId, slot), 'equip')) {
      equips.add(1);
    }
  }
}

/**
 * The leader queues the party and waits until the match has settled and they're free again. Only the leader checks the
 * status (the party shares one ticket, so everyone's is the same), and only when it could have changed: until they're
 * matched, then again once the match is due to end.
 */
async function playMatch() {
  const queuedAt = Date.now();
  const queued = expectOk(await api.queue(party), 'queue');
  let matchedAt = null;

  // Check even if queueing failed, so the party only moves on once it's actually free.
  let timedOut = false;
  while (true) {
    sleep(POLL_INTERVAL_SECONDS);
    const status = (await api.getMatchStatus(party[0])).json('status');
    if (status === 'inMatch' && matchedAt === null) {
      matchedAt = Date.now();
      if (queued) matchmakingWait.add(matchedAt - queuedAt);
      sleep(MATCH_WAIT_SECONDS - POLL_INTERVAL_SECONDS); // The loop sleeps the rest.
    } else if (status === 'idle') {
      if (queued && matchedAt === null) {
        // Free again without ever being in a match: the server timed the party out of the queue.
        queueTimeouts.add(1);
      } else if (queued) {
        matchCycle.add(Date.now() - queuedAt);
      }
      return;
    }

    // Counted once, then keep checking: moving on while still in a match would only cause 409s.
    if (!timedOut && matchedAt !== null && Date.now() - matchedAt > IN_MATCH_TIMEOUT_MS) {
      timedOut = true;
      matchTimeouts.add(1);
    }
  }
}

function expectOk(response, action) {
  const ok = check(response, { [`${action} succeeded`]: (r) => r.status === 200 });
  if (response.status === 409) {
    unexpectedConflicts.add(1, { action });
  }
  return ok;
}

/** Milliseconds in a k6-style duration such as '90s', '3m' or '1h30m'. */
function parseDurationMs(duration) {
  const unitsMs = { ms: 1, s: 1000, m: 60 * 1000, h: 60 * 60 * 1000 };
  let total = 0;
  for (const [, amount, unit] of duration.matchAll(/(\d+(?:\.\d+)?)(ms|s|m|h)/g)) {
    total += Number(amount) * unitsMs[unit];
  }
  return total;
}
