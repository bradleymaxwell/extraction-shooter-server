import http from 'k6/http';
import { check, fail, sleep } from 'k6';
import { Counter, Trend } from 'k6/metrics';
import * as api from './lib/api.js';
import { pickClaims, pickEquips, rollPartySize } from './lib/choices.js';

const POLL_INTERVAL_SECONDS = 2;
const MATCH_TIMEOUT_MS = 5 * 60 * 1000;

const matchmakingWait = new Trend('matchmaking_wait', true); // queued -> in a match
const matchCycle = new Trend('match_cycle', true); // queued -> free again (match settled)
const itemsClaimed = new Counter('items_claimed');
const equips = new Counter('equips');
const matchTimeouts = new Counter('match_timeouts');
// The party is only sent to claim, equip or queue once the status says idle, so a 409 there is unexpected.
const unexpectedConflicts = new Counter('unexpected_conflicts');

export const options = {
  scenarios: {
    parties: {
      executor: 'ramping-vus',
      startVUs: 0,
      stages: [
        { duration: __ENV.RAMP || '2m', target: Number(__ENV.PARTIES || 50) },
        { duration: __ENV.HOLD || '10m', target: Number(__ENV.PARTIES || 50) },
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
export function setup() {
  const response = api.getItems();
  if (response.status !== 200) {
    fail(`GET /items returned ${response.status}`);
  }

  const itemsById = {};
  for (const item of response.json()) {
    itemsById[item.id] = { slot: item.slot, gearScore: item.gearScore };
  }
  return { itemsById };
}

// Module-level state is per VU: each VU plays one party for the whole test.
let party = null;

export default function (data) {
  if (party === null) {
    party = createParty();
  }

  for (const userId of party) {
    claimBestInboxItems(userId, data.itemsById);
    equipBestLoadout(userId, data.itemsById);
  }

  playMatch();
  sleep(1 + Math.random() * 4);
}

function createParty() {
  const size = rollPartySize();
  const userIds = [];
  for (let i = 0; i < size; i++) {
    const response = api.createUser();
    if (!check(response, { 'user created': (r) => r.status === 200 })) {
      fail(`POST /user returned ${response.status}`);
    }
    userIds.push(response.json('userId'));
  }
  return userIds;
}

function claimBestInboxItems(userId, itemsById) {
  const inboxItems = api.getInbox(userId).json('items');
  if (inboxItems.length === 0) {
    return;
  }

  const stashSlots = api.getStash(userId).json('slots');
  const itemInstanceIds = pickClaims(inboxItems, stashSlots, itemsById);
  if (itemInstanceIds.length === 0) {
    return; // stash full
  }

  const response = api.claimInbox(userId, itemInstanceIds);
  if (expectOk(response, 'claim')) {
    itemsClaimed.add(response.json('claimedItems').length);
  }
}

function equipBestLoadout(userId, itemsById) {
  const stashSlots = api.getStash(userId).json('slots');
  for (const slot of pickEquips(stashSlots, itemsById)) {
    if (expectOk(api.equip(userId, slot), 'equip')) {
      equips.add(1);
    }
  }
}

/** Queues the party and waits until the match has settled and they're free again. */
function playMatch() {
  const queuedAt = Date.now();
  const queued = expectOk(api.queue(party), 'queue');
  let matchedAt = null;

  // Poll even if queueing failed, so the party only moves on once it's actually free.
  while (Date.now() - queuedAt < MATCH_TIMEOUT_MS) {
    sleep(POLL_INTERVAL_SECONDS);
    const status = api.getMatchStatus(party[0]).json('status');
    if (status === 'inMatch' && matchedAt === null) {
      matchedAt = Date.now();
      if (queued) matchmakingWait.add(matchedAt - queuedAt);
    } else if (status === 'idle') {
      if (queued) matchCycle.add(Date.now() - queuedAt);
      return;
    }
  }

  matchTimeouts.add(1);
}

function expectOk(response, action) {
  const ok = check(response, { [`${action} succeeded`]: (r) => r.status === 200 });
  if (response.status === 409) {
    unexpectedConflicts.add(1, { action });
  }
  return ok;
}
