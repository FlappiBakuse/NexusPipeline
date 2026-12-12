import assert from 'node:assert/strict';

export async function checkRunMonitor(page, capture, enableFrame) {
  await page.getByRole('link', { name: '运行中心' }).click();
  await page.getByText('手动启动任务，观察实时输出并及时取消运行。', { exact: true }).waitFor();
  const summaryRows = card => card.locator('.step-card').evaluateAll(buttons => buttons.map(button => {
    const rows = [...button.querySelectorAll('.step-entry')];
    const box = button.getBoundingClientRect();
    const positions = rows.map(row => row.getBoundingClientRect());
    return { count: rows.length, active: rows.filter(row => row.hasAttribute('aria-current')).length,
      pitch: positions[1].top - positions[0].top, fits: positions.at(-1).bottom <= box.bottom, height: box.height };
  }));
  const launchButton = page.getByRole('button', { name: '新建运行' });
  await launchButton.click();
  await page.locator('.target-controls').waitFor();
  const launcher = page.locator('nexus-modal:has(.dispatch-targets)');
  const target = launcher.locator('nexus-select').last();
  await launcher.getByRole('button', { name: '检查运行计划' }).click();
  await page.locator('nexus-toast').getByText('请选择脚本实例').waitFor();
  assert.equal(await target.getAttribute('aria-invalid'), 'true');
  assert.equal(await target.locator('input').getAttribute('aria-invalid'), 'true');
  await capture(page, 'dispatch-required.png');
  await launcher.getByRole('combobox', { name: '目标类型' }).click();
  await page.getByRole('option', { name: '调度队列' }).click();
  assert.notEqual(await target.getAttribute('aria-invalid'), 'true');
  await launcher.getByRole('button', { name: '执行队列' }).click();
  await page.locator('nexus-toast').getByText('请选择调度队列').waitFor();
  assert.equal(await target.locator('input').getAttribute('aria-invalid'), 'true');
  await capture(page, 'dispatch-queue-required.png');
  await launcher.getByRole('button', { name: '关闭', exact: true }).click();
  await page.locator('.target-controls').waitFor({ state: 'hidden' });
  const singleQueue = await summaryRows(page.locator('.running-item').first());
  assert.deepEqual(singleQueue.map(row => row.count), [3, 3]);
  assert.equal(singleQueue[0].height, singleQueue[1].height);
  await capture(page, 'dispatch-single.png');
  await page.getByRole('button', { name: '开启双路分屏' }).click();
  const cards = page.locator('.running-item');
  const queue = cards.first();
  const generic = cards.last();
  await generic.getByText('通用脚本 · 本地备份', { exact: true }).waitFor();
  assert.equal(await generic.locator('.running-steps').count(), 0);
  assert.equal(await page.locator('.dispatch-detail-scroll, .log-resize').count(), 0);
  const geometry = () => cards.evaluateAll(items => items.map(item => {
    const frame = item.querySelector('.screenshot-panel').getBoundingClientRect();
    const log = item.querySelector('.run-log-panel').getBoundingClientRect();
    return { x: frame.x, y: frame.y, width: frame.width, height: frame.height, logX: log.x, logY: log.y, bottom: log.bottom };
  }));
  await queue.locator('.screenshot-status').waitFor();
  const waiting = await geometry();
  assert.equal(waiting.length, 2);
  assert.equal(Math.round(waiting[1].x), Math.round(waiting[1].logX));
  assert(waiting.every(pane => pane.y < pane.logY && pane.bottom <= 720), JSON.stringify(waiting));
  const pageFit = async () => {
    const layout = await page.locator('.workspace-scroll').evaluate(scroll => {
      const viewport = scroll.shadowRoot.querySelector('.viewport');
      const main = scroll.querySelector('main');
      const bottom = main.getBoundingClientRect().bottom - parseFloat(getComputedStyle(main).paddingBottom);
      return { overflow: viewport.scrollHeight - viewport.clientHeight,
        gaps: Array.from(main.querySelectorAll('.dispatch-running'), pane => Math.abs(pane.getBoundingClientRect().bottom - bottom)) };
    });
    assert.equal(layout.overflow, 0, JSON.stringify(layout));
    assert(layout.gaps.every(gap => gap <= 1), JSON.stringify(layout));
  };
  await pageFit();
  const twoRows = await summaryRows(queue);
  assert.deepEqual(twoRows.map(({ height, ...row }) => row), [
    { count: 2, active: 1, pitch: 22, fits: true }, { count: 2, active: 1, pitch: 22, fits: true }
  ]);
  const aligned = await queue.locator('.running-overview').evaluate(overview => {
    const steps = overview.querySelector('.running-steps').getBoundingClientRect();
    const media = overview.querySelector('.screenshot-panel').getBoundingClientRect();
    return media.right < steps.left && Math.abs(media.top - steps.top) < 1 && Math.abs(media.bottom - steps.bottom) < 1;
  });
  assert(aligned);
  await capture(page, 'dispatch-split-waiting.png');
  enableFrame();
  await queue.getByRole('button', { name: '立即刷新' }).click();
  await queue.locator('.screenshot-image').waitFor();
  assert.deepEqual(await geometry(), waiting);
  await queue.getByRole('button', { name: '暂停预览' }).click();
  assert(await queue.locator('.screenshot-image').isVisible());
  await queue.getByRole('button', { name: '放大实时画面' }).click();
  const frameDialog = page.getByRole('dialog', { name: '实时画面' });
  await queue.locator('.screenshot-panel nexus-modal img').waitFor();
  await frameDialog.getByRole('button', { name: '关闭', exact: true }).last().click();

  const steps = queue.getByRole('button', { name: '查看全部队列步骤' });
  await steps.click();
  const detail = page.getByRole('dialog', { name: '队列步骤进度' });
  const queueSteps = queue.locator('.run-steps nexus-modal');
  await queueSteps.locator('.step-timeline [aria-current=step]').getByText('script-8').waitFor();
  const narrow = await detail.boundingBox();
  const close = await detail.getByRole('button', { name: '关闭' }).boundingBox();
  assert.deepEqual([close.width, close.height], [40, 40]);
  await capture(page, 'dispatch-steps.png');
  assert.equal(narrow.width, 680);
  assert.equal(narrow.height, 452);
  const next = queueSteps.getByRole('button', { name: '下一页' });
  assert((await next.boundingBox()).x > narrow.x + narrow.width * .7);
  await next.click();
  assert.deepEqual(await detail.boundingBox(), narrow);
  await queueSteps.getByText('script-18').waitFor();
  assert.deepEqual(await queueSteps.locator('.step-timeline li').evaluateAll(rows => rows.map(row =>
    getComputedStyle(row, '::after').content)), ['""', '""', '""', '""', '""', 'none']);
  await detail.getByRole('button', { name: '关闭' }).click();
  await queue.getByRole('button', { name: '查看全部任务步骤' }).click();
  const tasks = page.getByRole('dialog', { name: '任务步骤' });
  const taskSteps = queue.locator('.running-steps .step-strip').last().locator('nexus-modal');
  await taskSteps.getByRole('button', { name: '下一页' }).click();
  await taskSteps.getByText('任务 8').waitFor();
  await tasks.getByRole('button', { name: '关闭' }).click();

  await generic.getByRole('button', { name: '搜索日志' }).click();
  const search = generic.getByRole('searchbox');
  await search.fill('missing-log-pattern');
  await generic.getByText('暂无匹配的日志').waitFor();
  await generic.getByRole('button', { name: '搜索日志' }).click();
  await generic.getByRole('button', { name: '放大日志' }).click();
  const log = page.getByRole('dialog', { name: '实时日志' });
  const logModal = generic.locator('.run-log-panel nexus-modal');
  await logModal.getByText(/synthetic step update/).waitFor();
  const source = logModal.getByRole('group', { name: '日志来源' });
  await source.getByRole('button', { name: '主任务' }).click();
  assert.equal(await source.getByRole('button', { name: '主任务' }).getAttribute('aria-pressed'), 'true');
  assert.equal(await source.getByRole('button', { name: '全部' }).getAttribute('aria-pressed'), 'false');
  const wide = await log.boundingBox();
  assert.equal(wide.width, 960);
  assert.equal(wide.height, narrow.height);
  await log.getByRole('button', { name: '关闭', exact: true }).last().click();
  await page.getByRole('tab', { name: /专项脚本验收/ }).click();
  await pageFit();
  const fiveRows = await summaryRows(cards.first());
  assert.deepEqual(fiveRows.map(({ height, ...row }) => row), [{ count: 5, active: 1, pitch: 26, fits: true }]);
  const alignment = await page.locator('.dispatch-workspace').evaluate(workspace => {
    const boxes = (selector, parent = document) => Array.from(parent.querySelectorAll(selector), node => node.getBoundingClientRect());
    const centers = group => group.map(box => box.top + box.height / 2);
    const main = workspace.closest('main');
    const header = main.querySelector('.workspace-header').getBoundingClientRect();
    const expectedGap = parseFloat(getComputedStyle(main).getPropertyValue('--workspace-card-gap'));
    const launch = main.querySelector('.launch-run').getBoundingClientRect();
    const controls = workspace.querySelector('.dispatch-controls').getBoundingClientRect();
    const panes = workspace.querySelector('.dispatch-panes').getBoundingClientRect();
    const actionHeights = boxes('.launch-run, .dispatch-tab, .dispatch-view, .running-item header > button.danger')
      .map(box => box.height);
    const cardBounds = boxes('.dispatch-running', workspace);
    const groups = [
      [launch.top + launch.height / 2, header.top + header.height / 2],
      [controls.top - header.bottom, panes.top - controls.bottom, cardBounds[1].left - cardBounds[0].right, expectedGap],
      [...actionHeights, 40],
      centers(boxes('.dispatch-tab, .dispatch-split', workspace)),
      boxes('.run-progress', workspace).map(box => box.top),
      boxes('.script-log-toolbar', workspace).map(box => box.top)
    ];
    for (const panel of workspace.querySelectorAll('.running-item')) {
      groups.push(centers(boxes('.script-log-roles button, .log-expand', panel).filter(box => box.width)));
      groups.push(centers(boxes('.screenshot-actions nexus-icon-button', panel)));
    }
    return groups.map(group => Math.max(...group) - Math.min(...group));
  });
  assert(alignment.every(delta => delta <= 1), JSON.stringify(alignment));
  await capture(page, 'dispatch-split-task-and-queue.png');
  await page.getByRole('tab', { name: /本地备份/ }).click();
  await page.getByRole('button', { name: '单路', exact: true }).click();
  await pageFit();
  await capture(page, 'dispatch-generic-single.png');
  const single = await geometry();
  assert.equal(single.length, 1);
  assert(single[0].logX > single[0].x && single[0].bottom <= 720);
  await page.setViewportSize({ width: 390, height: 720 });
  assert(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
  await pageFit();
  await capture(page, 'dispatch-mobile-generic.png');
  await page.getByRole('tab', { name: /专项脚本验收/ }).click();
  await page.locator('.running-steps').waitFor();
  await page.setViewportSize({ width: 390, height: 820 });
  await pageFit();
  await capture(page, 'dispatch-mobile.png');
}
