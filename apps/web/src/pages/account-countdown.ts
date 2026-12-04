export function accountCountdown<T>(visible: () => boolean, tick: (refreshDue: boolean) => number | undefined,
  schedule: (callback: () => void, delay: number) => T, unschedule: (timer: T) => void) {
  let timer: { id: T } | undefined;
  function stop() {
    if (timer) unschedule(timer.id);
    timer = undefined;
  }
  function update(refreshDue = true) {
    stop();
    if (!visible()) return;
    const delay = tick(refreshDue);
    if (delay === undefined) return;
    const entry = { id: schedule(() => { if (timer === entry) update(); }, delay) };
    timer = entry;
  }
  return { update, stop };
}
