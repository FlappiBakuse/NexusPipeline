import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import path from 'node:path';

const day = 86400000;
export const dashboardToday = Date.parse('2026-12-12T00:30:00Z');
const queueId = 'ade5df2f-7f2e-43b0-855c-af31c95322f8';
export const dashboardBundle = {
  queues: [{ id: queueId, name: '晚间巡检队列', scheduleEnabled: true, scriptIds: [queueId],
    notifyEnabled: false, notificationTaskIds: [], completionAction: 'none', order: 0 }],
  schedules: [12 * 60, 18 * 60 + 30, 21 * 60].map((localMinute, index) => ({
    id: 'bc366486-0e62-488a-bafb-fd926f6c0f1' + index, queueId, enabled: true,
    timeZoneId: index === 2 ? 'Asia/Tokyo' : 'Asia/Shanghai', localMinute, weekdays: [6], missedPolicy: 'skip'
  }))
};

export function fixtureSummary(request, density = 'normal') {
  const query = new URL(request.url, 'http://localhost').searchParams;
  const count = (Date.parse(query.get('endedUntilExclusive')) - Date.parse(query.get('endedFromInclusive'))) / day;
  assert([7, 28, 30, 252].includes(count));
  const days = Array.from({ length: count }, (_, index) => {
    const date = new Date(dashboardToday - index * day).toISOString().slice(0, 10);
    const seed = index * 37 % 19;
    const runs = density === 'empty' ? 0 : density === 'single' ? Number(index === 0) : seed === 4 ? 0 : index === 0 ? 16 : 2 + seed;
    const failed = runs && index % 11 === 0 ? 1 : 0;
    return { date, totals: { runs, succeeded: runs - failed, failed, cancelled: 0, unverified: 0,
      measuredCount: runs, measuredMilliseconds: runs * (155000 + seed * 10000), lowerBoundCount: 0, unknownDurationCount: 0 } };
  });
  const totals = Object.fromEntries(Object.keys(days[0].totals).map(key => [key, days.reduce((sum, item) => sum + item.totals[key], 0)]));
  return { days, totals };
}

export function fixtureRecords() {
  return { items: ['04:10', '04:10', '04:20', '08:25'].map((time, index) => {
    const runId = '74d525db-d56c-4541-ba51-34eb8787b1f' + index;
    return { automationId: index === 1 ? runId : queueId, userId: null, endedAt: '2026-12-12T' + time + ':00+09:00',
      durationKind: 'measured', durationMilliseconds: 300000, endTimeKind: 'measuredTerminal',
      finalAttempt: { runId, attemptId: runId, lifecycle: 'completed', recovery: 'notRequired' } };
  }) };
}

export async function realActivityFixture(directory) {
  const manifest = JSON.parse(await readFile(path.join(directory, 'manifest.json'), 'utf8'));
  const entry = await readFile(path.join(directory, manifest.frontend.entry), 'base64');
  const styles = await Promise.all(manifest.frontend.styles.map(file => readFile(path.join(directory, file), 'base64')));
  const fixture = JSON.parse(await readFile(path.join(directory, 'debug-fixtures', 'heavy.json'), 'utf8'));
  const feeds = fixture.documents.filter(item => ['feed-ww', 'feed-ys'].includes(item.name)).map(({ content }) => {
    const { feedId, overview } = content.content;
    return { id: feedId, game: feedId.split('/')[0], server: '国服', progressionId: 'default', contentLocale: 'zh-CN',
      enabled: true, overview: { ...overview, coverId: feedId.startsWith('wuthering') ? 'ww' : 'ys' }, events: [], cacheState: 'fresh' };
  }).sort((a, b) => b.id.localeCompare(a.id));
  assert.equal(feeds.length, 2);
  const image = Object.fromEntries(await Promise.all(['ww', 'ys'].map(async id => [id,
    await readFile(path.join(directory, 'debug-fixtures', 'images', id + '.png'))])));
  return { manifest, assets: { entry, styles }, feeds, image,
    state: { revision: 1, settingsRevision: 1, feeds, selectedFeedIds: feeds.map(feed => feed.id),
      serverNowUtc: new Date(dashboardToday).toISOString(), displayZone: 'Asia/Tokyo',
      rotationSeconds: 120, pauseOnHover: true, pauseWhenHidden: true } };
}

async function rows(page, expected) {
  const grid = page.locator('.dashboard-grid:visible');
  await grid.locator(':scope > [data-card]').nth(expected.flat().length - 1).waitFor();
  await page.waitForFunction(expected => {
    const cards = [...document.querySelectorAll('.dashboard-grid > [data-card]')];
    return cards.length === expected.flat().length && expected.every(row => {
      const elements = row.map(id => cards.find(card => card.dataset.card === id)?.getBoundingClientRect());
      return elements.every(rect => rect && rect.top === elements[0].top) &&
        Math.abs(elements.at(-1).right - cards[0].parentElement.getBoundingClientRect().right) <= 1;
    });
  }, expected);
  const layout = await grid.evaluate(element => {
    const grid = element.getBoundingClientRect();
    const style = getComputedStyle(element);
    const tracks = style.gridTemplateColumns.split(' ').map(track => parseFloat(track));
    const gap = parseFloat(style.columnGap);
    const byTop = new Map();
    for (const card of element.querySelectorAll(':scope > [data-card]')) {
      const { top, left, right, bottom } = card.getBoundingClientRect();
      const row = byTop.get(top) ?? [];
      const span = Number(card.style.gridColumn.match(/span (\d+)/)?.[1]);
      row.push({ id: card.dataset.card, left, right, bottom, span, overflow: card.scrollWidth > card.clientWidth + 1 });
      byTop.set(top, row);
    }
    return { left: grid.left, right: grid.right, tracks, gap, rows: [...byTop.values()] };
  });
  assert.deepEqual(layout.rows.map(row => row.map(card => card.id)), expected);
  assert.equal(layout.tracks.length, 12);
  for (const row of layout.rows) {
    assert(Math.abs(row[0].left - layout.left) <= 1 && Math.abs(row.at(-1).right - layout.right) <= 1);
    assert.equal(row.reduce((total, card) => total + card.span, 0), 12);
    let start = 0;
    row.forEach((card, index) => {
      assert(!card.overflow);
      assert(Math.abs(card.bottom - row[0].bottom) <= 1);
      if (index) assert(Math.abs(card.left - row[index - 1].right - layout.gap) <= 1);
      const tracks = layout.tracks.slice(start, start + card.span).reduce((total, width) => total + width, 0);
      assert(Math.abs(card.right - card.left - tracks - (card.span - 1) * layout.gap) <= 1);
      start += card.span;
    });
  }
}

const pulse = 'orbit-rings', rhythm = 'rhythm-dial', heat = 'heatmap-90d', memo = 'quick-memo', time = 'time-saved', wave = 'weekly-wave';
const activity = 'game-activities';
async function squareHeat(grid) {
  await grid.locator('.dashboard-heat-grid span').first().waitFor();
  const result = await grid.locator('.dashboard-heat-grid').evaluate(async node => {
    await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)));
    const box = node.closest('.dashboard-heat-plot').getBoundingClientRect();
    const squares = [...node.children].map(el => el.getBoundingClientRect());
    const gap = parseFloat(getComputedStyle(node).columnGap);
    const expected = Math.min(36, Math.ceil((box.width + gap) / Math.min(32, (box.height + gap) / 7)));
    return { count: squares.length, expected, fits: squares.every(r => r.width > 0 && Math.abs(r.width - r.height) < .02 &&
      r.left >= box.left - 1 && r.right <= box.right + 1 && r.top >= box.top - 1 && r.bottom <= box.bottom + 1) };
  });
  assert.equal(result.count, result.expected * 7);
  assert(result.fits);
  assert(await grid.locator('.dashboard-heat .dashboard-kpis b').evaluateAll(values => values.every(value => {
    const column = value.closest('.dashboard-kpis').getBoundingClientRect();
    const number = value.getBoundingClientRect();
    return Math.abs(number.left + number.right - column.left - column.right) <= 2;
  })));
  assert.equal(await grid.locator('.dashboard-weeks').count(), 0);
}

export async function checkDashboard(page, capture, realPlugin) {
  await page.locator('a[href="#/dashboard"]').click();
  const defaults = [...(realPlugin ? [[activity, pulse]] : [[pulse]]), [rhythm], [memo, time], [heat]];
  const dashboard = page.locator('.dashboard-grid:visible');
  const active = id => dashboard.locator('[data-card=' + id + ']');
  const plugin = active(activity);
  const edit = () => page.getByRole('button', { name: '编辑页面布局', exact: true }).click();
  const modal = page.locator('nexus-modal:has(.layout-fields)');
  const row = id => modal.locator('article[data-item-id=' + id + ']');
  const action = (id, name) => row(id).getByRole('button', { name, exact: true }).click();
  const tab = (id, name) => row(id).getByRole('tab', { name, exact: true });
  const close = name => modal.getByRole('button', { name, exact: true }).click();
  await rows(page, defaults);
  assert.equal(await page.locator('.dashboard-date').count(), 0);
  if (realPlugin) {
    await plugin.locator('img').first().waitFor();
    assert.equal(await plugin.locator('.activity-tools button').count(), 3);
  }
  await squareHeat(dashboard);
  await active(rhythm).locator('.way.ended').first().waitFor();
  assert.equal(await active(rhythm).locator('.way.ended').count(), 2);
  assert.equal(await active(rhythm).locator('.way.soon .routeText b').textContent(), '13:00');
  assert.equal(await active(rhythm).locator('.clockrail i').count(), 24);
  const cluster = active(rhythm).locator('.way').filter({ hasText: /^3/ });
  await cluster.click();
  const details = page.locator('nexus-modal:has(.slot)');
  await details.waitFor();
  assert.deepEqual(await details.locator('time').allTextContents(), ['04:10', '04:10', '04:20']);
  assert.deepEqual(await details.locator('.slot span').allTextContents(), ['晚间巡检队列', '已结束运行', '晚间巡检队列']);
  await capture(page, 'overview-slot-detail.png');
  await page.keyboard.press('Escape');
  assert(await details.isVisible());
  await details.getByRole('button', { name: '关闭', exact: true }).click();
  await details.waitFor({ state: 'hidden' });
  assert(await cluster.evaluate(element => element === document.activeElement));
  await active(pulse).getByRole('button', { name: /94%/ }).click();
  assert.equal(await active(pulse).getByRole('button', { pressed: true }).count(), 1);
  const note = active(memo).locator('textarea');
  await note.first().fill('检查新账号的绑定');
  await note.first().press('End');
  await note.first().press('Enter');
  await note.nth(1).fill('星铁活动前更新脚本');
  await active(memo).getByRole('button', { name: '添加或取消当前行复选框' }).click();
  await active(memo).getByRole('checkbox').check();
  await active(memo).getByRole('button', { name: '切换纸张颜色' }).click();
  for (const text of ['今晚换队\n调整日程', '鸣潮活动今晚截止']) {
    await active(memo).getByRole('button', { name: '新便签' }).click();
    await note.last().fill(text);
  }
  assert.equal(await active(memo).getByRole('button', { name: '新便签' }).count(), 0);
  await page.reload();
  await note.first().waitFor();
  assert.equal(await note.first().inputValue(), '检查新账号的绑定');
  assert.equal(await note.nth(2).inputValue(), '今晚换队\n调整日程');
  assert(await active(memo).getByRole('checkbox').isChecked());
  const check = await active(memo).getByRole('checkbox').boundingBox();
  assert.equal(check.width, check.height);
  await capture(page, 'overview-default.png');
  await page.setViewportSize({ width: 1280, height: 720 });
  await capture(page, 'overview-720p.png');
  await page.setViewportSize({ width: 1280, height: 1040 });
  await edit();
  const handle = row(pulse).locator('nexus-drag-handle').getByRole('button');
  await handle.press('ArrowDown');
  assert.deepEqual((await dashboard.locator(':scope > [data-card]').evaluateAll(cards => cards.map(el => el.dataset.card))).slice(-5), [rhythm, pulse, memo, time, heat]);
  await handle.press('ArrowUp');
  await rows(page, defaults);
  await action(wave, '添加');
  await tab(memo, '大').click();
  await tab(heat, '中').click();
  await tab(time, '大').click();
  await tab(pulse, '大').click();
  if (realPlugin) await tab(activity, '超大').click();
  await capture(page, 'overview-editor.png');
  await close('保存');
  await modal.waitFor({ state: 'hidden' });
  await page.reload();
  const expanded = [...(realPlugin ? [[activity]] : []), [pulse], [rhythm], [memo], [time], [heat, wave]];
  await rows(page, expanded);
  assert.equal(await active(memo).locator('.sticky').count(), 3);
  if (realPlugin) assert.equal(await plugin.getAttribute('data-size'), 'extra');
  assert.equal(await active(wave).locator('.bars > div').count(), 14);
  await squareHeat(dashboard);
  await capture(page, 'overview-expanded.png', 9999);
  await page.setViewportSize({ width: 390, height: 844 });
  await rows(page, expanded.flat().map(id => [id]));
  await squareHeat(dashboard);
  assert.equal(await active(memo).locator('.sticky').count(), 1);
  await active(memo).getByRole('button', { name: '下一张便签' }).click();
  assert.equal(await note.first().inputValue(), '今晚换队\n调整日程');
  await capture(page, 'overview-mobile.png');
  await capture(page, 'overview-mobile-heat.png', 9999);
  await edit();
  assert(await tab(memo, '大').isDisabled());
  assert(await tab(memo, '中').isDisabled());
  assert(await tab(memo, '小').isEnabled());
  if (realPlugin) assert(await tab(activity, '中').isDisabled());
  assert(await modal.locator('article:has(nexus-tabs)').evaluateAll(rows => rows.every(row => {
    const controls = row.querySelector('nexus-tabs');
    return controls.clientWidth > 100 && controls.scrollWidth <= controls.clientWidth + 1 &&
      controls.getBoundingClientRect().right <= row.getBoundingClientRect().right;
  })));
  await capture(page, 'overview-editor-mobile.png');
  await close('取消');
  await modal.waitFor({ state: 'hidden' });
  await page.setViewportSize({ width: 1280, height: 1040 });
  await rows(page, expanded);
  await edit();
  for (const id of [pulse, rhythm, memo, heat, time]) await action(id, '移除');
  if (realPlugin) await action(activity, '移除');
  await rows(page, [[wave]]);
  await active(wave).locator('.bars').first().waitFor();
  assert.equal(await active(wave).locator('.bars > div').count(), 28);
  await close('取消');
  await modal.waitFor({ state: 'hidden' });
  await rows(page, expanded);
  await edit();
  await close('恢复默认');
  await close('保存');
  await modal.waitFor({ state: 'hidden' });
  await rows(page, defaults);
  await active(memo).getByRole('button', { name: '删除便签' }).first().click();
  await active(memo).getByRole('button', { name: '确认删除' }).click();
  assert.equal(await active(memo).getByRole('checkbox').count(), 0);
}

// Cover every supported slot with the built cards and the optional activity bundle.
export async function checkCardStates(page, output, mock, instanceId, realPlugin) {
  const ids = [activity, pulse, rhythm, heat, memo, time, wave];
  const records = [
    { id: 'one', text: '今晚 21:00 换队', done: null, color: 0 },
    { id: 'two', text: '检查活动材料', done: false, color: 0 },
    { id: 'three', text: '明日计划', done: null, color: 1, start: true },
    { id: 'four', text: '复查脚本更新', done: true, color: 1 },
    { id: 'five', text: '活动提醒', done: null, color: 2, start: true },
    { id: 'six', text: '周日领取奖励', done: null, color: 2 }
  ];
  mock.interface.values.dashboardCards = realPlugin ? ids : ids.slice(1);
  for (const [phase, density] of ['normal', 'single', 'empty'].entries()) {
    mock.density = density;
    await page.evaluate(([id, lines]) => localStorage.setItem('nexus.dashboard.memo.' + id, JSON.stringify(lines)),
      [instanceId, records.slice(0, [6, 2, 0][phase])]);
    for (const size of [1, 2, 3]) {
      const sizes = Object.fromEntries(mock.interface.values.dashboardCards.map(id =>
        [id, (id === activity ? ['medium', 'large', 'extra'] : ['small', 'medium', 'large'])[size - 1]]));
      mock.interface.values.dashboardSizes = sizes;
      await page.reload();
      await page.locator('a[href="#/dashboard"]').click();
      await squareHeat(page);
      if (realPlugin) await page.locator(phase === 2 ? '.activity-empty' : '.activity-cover').first().waitFor();
      await page.locator(phase === 2 ? '.trail .rest' : '.way').first().waitFor();
      await page.mouse.move(0, 0);
      for (const id of mock.interface.values.dashboardCards) {
        const card = page.locator('.dashboard-grid > [data-card="' + id + '"]');
        const name = 'actual-' + phase + '-' + ids.indexOf(id) + '-' + size;
        await card.screenshot({ path: path.join(output, name + '.png'), animations: 'disabled' });
        assert.equal(await card.getAttribute('data-size'), sizes[id]);
        assert(await card.evaluate(el => el.scrollWidth <= el.clientWidth + 1 && el.scrollHeight <= el.clientHeight + 1), name);
      }
      assert.equal(await page.locator('.sticky').count(), phase ? 1 : size);
      if (realPlugin) assert.equal(await page.locator('.activity-next:visible').count(), Number(!phase));
      assert.equal(await page.locator('.dashboard-spark').count(), Number(!phase));
      assert.equal(await page.locator('.dashboard-placeholder').count(), [0, 2, 3][phase]);
      assert.equal(await page.locator('.way').count(), [5, 2, 0][phase]);
    }
  }
}
