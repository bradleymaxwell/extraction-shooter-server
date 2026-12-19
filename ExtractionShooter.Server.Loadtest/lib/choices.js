// The decisions a real client would make, using the item manifest from GET /items.

// Matches StashRepository.StashCapacity on the server.
export const STASH_CAPACITY = 250;

/** 40% solo, 30% duo, 30% trio. */
export function rollPartySize() {
  const roll = Math.random();
  if (roll < 0.4) return 1;
  if (roll < 0.7) return 2;
  return 3;
}

/** Inbox items to claim: highest gear score first, only as many as the stash has free slots for. */
export function pickClaims(inboxItems, stashSlots, itemsById) {
  const freeSlots = STASH_CAPACITY - stashSlots.length;
  return inboxItems
    .slice()
    .sort((a, b) => itemsById[b.configId].gearScore - itemsById[a.configId].gearScore)
    .slice(0, Math.max(freeSlots, 0))
    .map((item) => item.instanceId);
}

/**
 * Stash slots to equip: the highest gear score item per slot type (ties: keep what's equipped, then the lowest slot),
 * leaving out ones that are already equipped.
 */
export function pickEquips(stashSlots, itemsById) {
  const bestBySlotType = {};
  for (const stashSlot of stashSlots) {
    const item = itemsById[stashSlot.configId];
    const best = bestBySlotType[item.slot];
    if (!best || isBetter(stashSlot, best, itemsById)) {
      bestBySlotType[item.slot] = stashSlot;
    }
  }

  return Object.values(bestBySlotType)
    .filter((stashSlot) => !stashSlot.isEquipped)
    .map((stashSlot) => stashSlot.slot);
}

function isBetter(candidate, current, itemsById) {
  const candidateScore = itemsById[candidate.configId].gearScore;
  const currentScore = itemsById[current.configId].gearScore;
  if (candidateScore !== currentScore) return candidateScore > currentScore;
  if (candidate.isEquipped !== current.isEquipped) return candidate.isEquipped;
  return candidate.slot < current.slot;
}
