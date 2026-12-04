'use strict';

const TRAY_RECLAIM_MS = 300_000;

function createTrayReclaim(release, schedule = setTimeout, unschedule = clearTimeout) {
  let hidden;

  function cancel(window) {
    if (hidden && (!window || hidden.window === window)) {
      unschedule(hidden.timer);
      hidden = undefined;
    }
  }

  function hide(window) {
    if (hidden?.window === window) return;
    cancel();
    const entry = { window };
    hidden = entry;
    const current = () => hidden === entry;
    async function reclaim() {
      if (!current()) return;
      const released = await release(window, current);
      if (!current()) return;
      if (released) cancel(window);
      else entry.timer = schedule(reclaim, 1000);
    }
    entry.timer = schedule(reclaim, TRAY_RECLAIM_MS);
  }

  return Object.freeze({ hide, cancel });
}

module.exports = { createTrayReclaim, TRAY_RECLAIM_MS };
