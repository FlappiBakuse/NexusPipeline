'use strict';

const TRAY_RECLAIM_MS = 300_000;

function createTrayReclaim(release, schedule, unschedule) {
  let hidden;

  function cancel(window) {
    if (hidden && (!window || hidden.window === window)) {
      if (hidden.timer !== undefined) unschedule(hidden.timer);
      hidden = undefined;
    }
  }

  function hide(window) {
    if (hidden?.window === window) return;
    cancel();
    const entry = { window, reclaim };
    hidden = entry;
    const current = () => hidden === entry;
    async function reclaim() {
      if (!current()) return;
      entry.timer = undefined;
      entry.running = true;
      const released = await release(window, current);
      entry.running = false;
      if (!current()) return;
      if (released) cancel(window);
      else if (entry.changed) {
        entry.changed = false;
        changed();
      }
    }
    entry.timer = schedule(reclaim, TRAY_RECLAIM_MS);
  }

  function changed() {
    if (!hidden || hidden.timer !== undefined) return;
    if (hidden.running) hidden.changed = true;
    else hidden.timer = schedule(hidden.reclaim, 0);
  }

  return Object.freeze({ hide, cancel, changed });
}

module.exports = { createTrayReclaim, TRAY_RECLAIM_MS };
