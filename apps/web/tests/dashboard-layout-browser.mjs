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

export function fixtureSummary(request) {
  const query = new URL(request.url, 'http://localhost').searchParams;
  const count = (Date.parse(query.get('endedUntilExclusive')) - Date.parse(query.get('endedFromInclusive'))) / day;
  assert([7, 28, 30, 252].includes(count));
  const days = Array.from({ length: count }, (_, index) => {
    const date = new Date(dashboardToday - index * day).toISOString().slice(0, 10);
    const seed = index * 37 % 19;
    const runs = seed === 4 ? 0 : index === 0 ? 16 : 2 + seed;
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
    const expected = Math.min(36, Math.ceil((box.width + gap) / Math.min(20, (box.height + gap) / 7)));
    return { count: squares.length, expected, fits: squares.every(r => r.width > 0 && Math.abs(r.width - r.height) < .02 &&
      r.left >= box.left - 1 && r.right <= box.right + 1 && r.top >= box.top - 1 && r.bottom <= box.bottom + 1) };
  });
  assert.equal(result.count, result.expected * 7);
  assert(result.fits);
  assert.equal(await grid.locator('.dashboard-weeks').count(), 0);
}

async function stackedTime(dashboard, span) {
  const card = dashboard.locator('[data-card=' + time + ']');
  await card.locator('.dashboard-share').waitFor();
  assert.equal(await card.evaluate(element => element.style.gridColumn), 'span ' + span);
  const pageWidth = dashboard.page().viewportSize().width;
  const geometry = await card.evaluate(element => {
    const plot = element.querySelector('.dashboard-duration-plot').getBoundingClientRect();
    const share = element.querySelector('.dashboard-share').getBoundingClientRect();
    const legend = getComputedStyle(element.querySelector('.dashboard-share-legend')).gridTemplateColumns;
    return { stacked: share.top >= plot.bottom && Math.abs(plot.left - share.left) <= 1 &&
      Math.abs(plot.width - share.width) <= 1, legendColumns: legend.split(' ').length };
  });
  assert.deepEqual(geometry, { stacked: true, legendColumns: span >= 7 && pageWidth >= 1150 ? 4 : 2 });
}

export async function checkDashboard(page, capture, realPlugin) {
  await page.locator('a[href="#/dashboard"]').click();
  await page.getByText('16', { exact: true }).first().waitFor();
  const defaults = realPlugin ? [[activity, pulse], [rhythm, heat], [memo, time]] : [[pulse, rhythm], [heat, memo, time]];
  await rows(page, defaults);
  const dashboard = page.locator('.dashboard-grid:visible');
  const plugin = dashboard.locator('[data-card=game-activities]');
  if (realPlugin) {
    await plugin.locator('img').first().waitFor();
    assert.equal(await dashboard.locator(':scope > [data-card]').first().getAttribute('data-card'), 'game-activities');
    const before = await plugin.boundingBox();
    assert(before.y === (await dashboard.locator('[data-card=orbit-rings]').boundingBox()).y);
  }
  await squareHeat(dashboard);
  assert.equal(await dashboard.locator('.dashboard-pipe-node.finished').count(), 2);
  assert.match(await dashboard.locator('.dashboard-pipe-readout small').textContent(), /13:00/);
  const track = dashboard.locator('.dashboard-pipe-track');
  assert.match(await track.getAttribute('d'), /^M\d+ \d+H\d+A\d+ \d+ 0 0 1 \d+ \d+H\d+$/);
  const aligned = await dashboard.locator('.dashboard-pipe-progress').evaluate(path => {
    const tip = path.getPointAtLength(path.getTotalLength()).matrixTransform(path.getScreenCTM());
    const dot = path.closest('.dashboard-pipe').querySelector('.dashboard-pipe-now').getBoundingClientRect();
    return Math.hypot(tip.x - dot.left - dot.width / 2, tip.y - dot.top - dot.height / 2) < 1;
  });
  assert.ok(aligned);
  assert.deepEqual(await dashboard.locator('.pipe-tick').allTextContents(), ['00:00', '06:00', '12:00', '18:00', '24:00']);
  const offsets = await dashboard.locator('.dashboard-metrics button').evaluateAll(buttons => {
    function center(element) {
      const { y, height } = element.getBoundingClientRect();
      return y + height / 2;
    }
    return buttons.map(button => Math.max(...[...button.children].map(el => Math.abs(center(button) - center(el)))));
  });
  assert.equal(offsets.length, 3);
  assert.ok(offsets.every(offset => offset <= 1), JSON.stringify(offsets));
  await stackedTime(dashboard, realPlugin ? 7 : 4);
  const empty = dashboard.getByText('暂无备忘', { exact: true });
  assert(await empty.evaluate(label => {
    const outer = label.parentElement.getBoundingClientRect(), inner = label.getBoundingClientRect();
    return Math.abs(outer.left + outer.width / 2 - inner.left - inner.width / 2) <= 1;
  }));
  await page.setViewportSize({ width: 1280, height: 720 });
  await capture(page, 'overview-720p-empty.png', 9999);
  const cluster = dashboard.locator('.dashboard-pipe-node').filter({ hasText: /^3$/ });
  await cluster.click();
  const details = dashboard.getByRole('region', { name: '时段明细' });
  assert.deepEqual(await details.locator('time').allTextContents(), ['04:10', '04:10', '04:20']);
  assert.deepEqual(await details.locator('li span').allTextContents(), ['晚间巡检队列', '已结束运行', '晚间巡检队列']);
  await capture(page, 'overview-pipe-detail.png', 9999);
  await page.keyboard.press('Escape');
  await details.waitFor({ state: 'hidden' });
  assert(await cluster.evaluate(element => element === document.activeElement));
  await page.setViewportSize({ width: 1280, height: 1120 });
  await dashboard.getByRole('button', { name: /94%/ }).click();
  assert.equal(await dashboard.locator('.dashboard-ring-readout strong').textContent(), '94%');
  await dashboard.getByRole('button', { name: /16.*今日运行/ }).click();
  const note = dashboard.getByRole('textbox', { name: '备忘录' }).first();
  for (const text of ['检查新账号的绑定', '星铁活动前更新脚本', '鸣潮活动今晚截止，优先刷']) {
    await dashboard.getByRole('button', { name: '新建备忘' }).click();
    assert(await note.evaluate(input => input.matches(':focus') && !input.value));
    await note.fill(text);
    await note.press('Enter');
  }
  await dashboard.getByRole('checkbox', { name: '检查新账号的绑定' }).check();
  await dashboard.getByRole('button', { name: '切换色标 · 蓝色' }).first().click();
  await page.reload();
  await note.waitFor();
  assert.equal(await note.inputValue(), '鸣潮活动今晚截止，优先刷');
  const check = await dashboard.getByRole('checkbox').first().boundingBox();
  assert.equal(check.width, check.height);
  assert(await dashboard.getByRole('checkbox', { name: '检查新账号的绑定' }).isChecked());
  await capture(page, 'overview-5cards.png');
  await page.setViewportSize({ width: 1280, height: 720 });
  assert.ok(await dashboard.locator('.dashboard-ring-readout span').evaluate(el =>
    el.clientHeight >= parseFloat(getComputedStyle(el).fontSize) && el.scrollHeight <= el.clientHeight + 1));
  await capture(page, 'overview-720p.png');
  if (realPlugin) {
    const banner = plugin.locator('.activity-carousel');
    const compact = await banner.boundingBox();
    const full = await dashboard.boundingBox();
    const resize = async (name, size) => {
      await page.emulateMedia({ reducedMotion: 'no-preference' });
      const metrics = await banner.getByRole('button', { name, exact: true }).evaluate(async button => {
        const el = button.closest('.activity-carousel');
        button.click();
        await new Promise(resolve => requestAnimationFrame(resolve));
        const animation = el.getAnimations()[0];
        if (!animation) throw new Error('Missing card transition ' + getComputedStyle(el).getPropertyValue('--nx-motion-duration-normal'));
        animation.pause();
        animation.currentTime = 120;
        const mid = el.getBoundingClientRect();
        const img = el.querySelector('img');
        const cover = img.getBoundingClientRect();
        animation.finish();
        await animation.finished;
        return { size: el.dataset.size, width: mid.width, height: mid.height, fit: getComputedStyle(img).objectFit,
          aligned: Math.abs(cover.width - mid.width) <= 3 && Math.abs(cover.height - mid.height) <= 3 };
      });
      assert.equal(metrics.size, size);
      assert.equal(metrics.fit, 'cover');
      assert(metrics.aligned);
      return metrics;
    };
    const expanding = await resize('放大至整行', 'wide');
    const wide = await banner.boundingBox();
    assert(expanding.width > compact.width && expanding.width < wide.width && Math.abs(wide.width - full.width) < 1);
    await capture(page, 'overview-wide.png');
    const growing = await resize('整行加高', 'tall');
    const tall = await banner.boundingBox();
    assert(growing.height > wide.height && growing.height < tall.height);
    await capture(page, 'overview-tall.png');
    const shrinking = await resize('缩为小卡片', 'compact');
    assert(shrinking.width < tall.width && shrinking.width > compact.width);
    assert.deepEqual(await banner.boundingBox(), compact);
    const interrupted = await banner.evaluate(async el => {
      const button = el.querySelector('.activity-tool');
      const frame = () => new Promise(resolve => requestAnimationFrame(resolve));
      button.click();
      await frame();
      const first = el.getAnimations()[0];
      first.pause();
      first.currentTime = 90;
      const width = el.getBoundingClientRect().width;
      button.click();
      await frame();
      const second = el.getAnimations()[0];
      second.pause();
      second.currentTime = 0;
      const delta = Math.abs(el.getBoundingClientRect().width - width);
      second.finish();
      return delta;
    });
    assert(interrupted < 1);
    await resize('缩为小卡片', 'compact');
    await rows(page, defaults);
  }
  await page.setViewportSize({ width: 1280, height: 1120 });
  const edit = () => page.getByRole('button', { name: '编辑页面布局', exact: true }).click();
  const modal = page.locator('nexus-modal:has(.layout-fields)');
  const action = (id, name) => modal.locator('article[data-item-id=' + id + ']').getByRole('button', { name, exact: true }).click();
  const active = id => dashboard.locator('[data-card=' + id + ']');
  const close = name => modal.getByRole('button', { name, exact: true }).click();
  await edit();
  const handle = modal.locator('article[data-item-id=' + pulse + '] nexus-drag-handle').getByRole('button');
  await handle.press('ArrowDown');
  await rows(page, realPlugin ? [[activity, rhythm], [pulse, heat], [memo, time]] : [[rhythm, pulse], [heat, memo, time]]);
  await handle.press('ArrowUp');
  await rows(page, defaults);
  await action(wave, '添加');
  await rows(page, realPlugin ? [[activity, pulse], [rhythm, heat], [memo, time, wave]] : [[pulse, rhythm], [heat, memo], [time, wave]]);
  await stackedTime(dashboard, realPlugin ? 4 : 7);
  assert.equal(await active(wave).locator('.dashboard-wave-bars > div:visible').count(), realPlugin ? 14 : 18);
  await close('保存');
  await modal.waitFor({ state: 'hidden' });
  await capture(page, 'overview-6cards.png');
  await edit();
  await action(memo, '移除');
  await action(time, '移除');
  if (realPlugin) await action('game-activities', '移除');
  await rows(page, [[pulse, rhythm], [heat, wave]]);
  await squareHeat(dashboard);
  assert.equal(await active(wave).locator('.dashboard-wave-bars > div:visible').count(), 18);
  await close('保存');
  await modal.waitFor({ state: 'hidden' });
  await page.reload();
  await rows(page, [[pulse, rhythm], [heat, wave]]);
  assert.equal(await plugin.count(), 0);
  await page.setViewportSize({ width: 1280, height: 720 });
  await capture(page, 'overview-4cards.png');
  await edit();
  for (const id of [pulse, rhythm, heat]) await action(id, '移除');
  await rows(page, [[wave]]);
  await active(wave).locator('.dashboard-wave-bars').waitFor();
  assert.equal(await active(wave).locator('.dashboard-wave-bars > div:visible').count(), 28);
  await close('取消');
  await modal.waitFor({ state: 'hidden' });
  await rows(page, [[pulse, rhythm], [heat, wave]]);
  await edit();
  await close('恢复默认');
  await close('保存');
  await modal.waitFor({ state: 'hidden' });
  await rows(page, defaults);
  await dashboard.getByRole('button', { name: '删除 · 检查新账号的绑定' }).click();
  assert.equal(await dashboard.getByRole('checkbox', { name: '检查新账号的绑定' }).count(), 0);
  await page.setViewportSize({ width: 390, height: 820 });
  await rows(page, [...(realPlugin ? [[activity]] : []), [pulse], [rhythm], [heat], [memo], [time]]);
  await squareHeat(dashboard);
  await stackedTime(dashboard, 12);
  await capture(page, 'overview-mobile.png');
  if (realPlugin) {
    await page.emulateMedia({ reducedMotion: 'reduce' });
    await plugin.getByRole('button', { name: '整行加高' }).click();
    const banner = plugin.locator('.activity-carousel');
    assert.equal((await banner.boundingBox()).height, 310);
    assert.equal(await banner.evaluate(el => el.getAnimations().length), 0);
    await capture(page, 'overview-mobile-tall.png');
    await plugin.getByRole('button', { name: '恢复整行' }).click();
    assert.equal((await banner.boundingBox()).height, 204);
    await page.emulateMedia({ reducedMotion: 'no-preference' });
  }
  await capture(page, 'overview-mobile-heat.png', 9999);
  await page.setViewportSize({ width: 1280, height: 820 });
  await edit();
  for (const id of [pulse, rhythm, heat, memo]) await action(id, '移除');
  if (realPlugin) await action('game-activities', '移除');
  await rows(page, [[time]]);
  await close('保存');
  await modal.waitFor({ state: 'hidden' });
  await stackedTime(dashboard, 12);
  await capture(page, 'overview-time-full-span.png');
}
