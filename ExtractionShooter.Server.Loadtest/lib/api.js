import http from 'k6/http';

const BASE_URL = __ENV.BASE_URL || 'http://localhost:5011';
const JSON_HEADERS = { 'Content-Type': 'application/json' };

// Requests are async, so the players in a party can act at the same time.
// Every request carries a fixed `name` tag so metrics group per endpoint rather than per URL (query strings differ).
function get(path, name) {
  return http.asyncRequest('GET', `${BASE_URL}${path}`, null, { tags: { name } });
}

function post(path, body, name) {
  return http.asyncRequest('POST', `${BASE_URL}${path}`, JSON.stringify(body), { headers: JSON_HEADERS, tags: { name } });
}

export const ENDPOINTS = [
  'GET /items',
  'POST /user',
  'GET /stash',
  'POST /stash',
  'GET /inbox',
  'POST /inbox/claim',
  'POST /match',
  'GET /match/status',
];

export function getItems() {
  return get('/items', 'GET /items');
}

export function createUser() {
  return post('/user', {}, 'POST /user');
}

export function getStash(userId) {
  return get(`/stash?userId=${userId}`, 'GET /stash');
}

export function equip(userId, slot) {
  return post('/stash', { userId, slot }, 'POST /stash');
}

export function getInbox(userId) {
  return get(`/inbox?userId=${userId}`, 'GET /inbox');
}

export function claimInbox(userId, itemInstanceIds) {
  return post('/inbox/claim', { userId, itemInstanceIds }, 'POST /inbox/claim');
}

export function queue(userIds) {
  return post('/match', { userIds }, 'POST /match');
}

export function getMatchStatus(userId) {
  return get(`/match/status?userId=${userId}`, 'GET /match/status');
}
