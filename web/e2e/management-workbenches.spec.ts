import { resolve } from 'node:path';
import { mkdirSync } from 'node:fs';
import { expect, test, type Page, type Route } from '@playwright/test';

const database = 'factory';
const now = '2026-07-10T08:00:00Z';

const schema = {
  measurements: [
    {
      name: 'sensor_readings',
      columns: [
        { name: 'time', role: 'time', dataType: 'TIMESTAMP' },
        { name: 'device_id', role: 'tag', dataType: 'STRING' },
        { name: 'temperature', role: 'field', dataType: 'DOUBLE' },
        { name: 'embedding', role: 'field', dataType: 'VECTOR(3)' },
      ],
    },
  ],
  tables: [
    {
      name: 'orders',
      columns: [
        { name: 'id', dataType: 'INT64', isPrimaryKey: true, isNullable: false, ordinal: 0 },
        { name: 'status', dataType: 'STRING', isPrimaryKey: false, isNullable: false, ordinal: 1 },
        { name: 'amount', dataType: 'DOUBLE', isPrimaryKey: false, isNullable: false, ordinal: 2 },
        { name: 'version', dataType: 'INT64', isPrimaryKey: false, isNullable: false, isRowVersion: true, ordinal: 3 },
      ],
      primaryKey: ['id'],
      indexes: [],
      foreignKeys: [],
      createdUtc: now,
    },
  ],
  documentCollections: [
    {
      name: 'device_profiles',
      jsonIndexes: [],
      fullTextIndexes: [{ name: 'profile_text', fields: ['$.name', '$.notes'], tokenizer: 'unicode', createdUtc: now, includedInBackup: true, rebuildable: true }],
      createdUtc: now,
      validator: { rules: [{ path: '$.name', required: true, type: 'string' }], validationAction: 'error' },
    },
  ],
  indexes: [],
  backupStatus: {
    backupCapable: true,
    hasRestoreManifest: false,
    segmentCount: 3,
    walFileCount: 1,
    totalBytes: 8192,
    memTablePointCount: 12,
    checkpointLsn: 42,
    nextSegmentId: 4,
  },
};

const vectorIndexes = [{
  measurement: 'sensor_readings',
  column: 'embedding',
  kind: 'hnsw',
  dimension: 3,
  metric: 'cosine',
  params: [{ key: 'm', value: '16' }],
  rowCount: 128,
}];

const fullTextIndexes = [{
  collection: 'device_profiles',
  name: 'profile_text',
  fields: ['$.name', '$.notes'],
  tokenizer: 'unicode',
  documentCount: 24,
  termCount: 310,
}];

const mqTopics = [{ topic: 'telemetry.raw', messageCount: 48, nextOffset: 48 }];
const buckets = [{ name: 'inspection-media', purpose: 'field evidence', createdUtc: now, updatedUtc: now, objectCount: 1, totalBytes: 2048 }];
const graphs = [{ name: 'plant_topology', storageId: '36600000-0000-0000-0000-000000000001', recordFormatVersion: 1 }];
const graphVertices = [
  { id: 1, elementVersion: 1, labels: [10], properties: [{ propertyId: 20, value: { kind: 4, string: 'Gateway' } }] },
  { id: 2, elementVersion: 1, labels: [11], properties: [{ propertyId: 20, value: { kind: 4, string: 'Pump 01' } }] },
  { id: 3, elementVersion: 1, labels: [11], properties: [{ propertyId: 20, value: { kind: 4, string: 'Pump 02' } }] },
];
const graphEdges = [
  { id: 100, elementVersion: 1, sourceId: 1, targetId: 2, labelId: 30, properties: [] },
  { id: 101, elementVersion: 1, sourceId: 1, targetId: 3, labelId: 30, properties: [] },
];

test.beforeEach(async ({ page }) => {
  await page.addInitScript(() => {
    localStorage.setItem('sndb.auth', JSON.stringify({
      username: 'admin',
      token: 'e2e-token',
      tokenId: 'e2e-token-id',
      isSuperuser: true,
    }));
    localStorage.setItem('sndb.sql.console.tabs.v1', JSON.stringify({
      tabs: [{
        id: 'e2e-sql-tab',
        title: 'Operations review',
        db: 'factory',
        sql: 'SELECT * FROM sensor_readings LIMIT 100',
        results: [],
        summary: '',
        errorMsg: '',
        ranOnce: false,
        source: 'manual',
        createdAt: 1,
        updatedAt: 1,
      }],
      activeTabId: 'e2e-sql-tab',
    }));

    class QuietEventSource {
      static readonly CONNECTING = 0;
      static readonly OPEN = 1;
      static readonly CLOSED = 2;
      readonly CONNECTING = 0;
      readonly OPEN = 1;
      readonly CLOSED = 2;
      readyState = 1;
      url = '';
      withCredentials = false;
      onopen: ((event: Event) => void) | null = null;
      onmessage: ((event: MessageEvent) => void) | null = null;
      onerror: ((event: Event) => void) | null = null;
      addEventListener(): void {}
      removeEventListener(): void {}
      dispatchEvent(): boolean { return true; }
      close(): void { this.readyState = 2; }
    }
    window.EventSource = QuietEventSource as unknown as typeof EventSource;
  });

  await mockManagementContracts(page);
  await page.route('**/healthz', (route) => json(route, { status: 'ok', databaseCount: 1, uptimeSeconds: 60 }));
  await page.route('**/healthz/ready', (route) => json(route, {
    status: 'Degraded',
    totalDuration: '00:00:00.0040000',
    entries: {
      segment_store_writable: { status: 'Healthy', description: 'Segment 存储目录可写。', duration: '00:00:00.0010000', tags: ['ready', 'storage'] },
      wal_writable: { status: 'Healthy', description: 'WAL 目录可写。', duration: '00:00:00.0010000', tags: ['ready', 'storage'] },
      copilot_provider_reachable: { status: 'Degraded', description: 'chat.api_key_missing', duration: '00:00:00.0010000', tags: ['ready', 'provider'] },
      copilot_embedding_provider_reachable: { status: 'Healthy', description: '本地 provider 已就绪。', duration: '00:00:00.0010000', tags: ['ready', 'provider'] },
    },
  }));
  await page.route('**/v1/diagnostics/slow-queries*', (route) => json(route, {
    enabled: true,
    thresholdMs: 10000,
    warningThresholdMs: 30000,
    criticalThresholdMs: 60000,
    capacity: 256,
    count: 1,
    items: [{
      timestampMs: Date.parse(now),
      database,
      sql: "SELECT * FROM sensor_readings WHERE device_id = 'line-01'",
      normalizedSql: 'SELECT * FROM sensor_readings WHERE device_id = ?',
      fingerprint: '7f21e18e761adb83',
      elapsedMs: 12480.5,
      rowCount: 42,
      recordsAffected: -1,
      failed: false,
      severity: 'slow',
    }],
  }));
  await page.route('**/v1/diagnostics/top-queries*', (route) => json(route, {
    enabled: true,
    capacity: 256,
    sampleCount: 7,
    items: [{
      database,
      normalizedSql: 'SELECT * FROM sensor_readings WHERE device_id = ?',
      fingerprint: '7f21e18e761adb83',
      count: 7,
      failedCount: 1,
      p50Ms: 11200,
      p95Ms: 18600,
      maxMs: 22400,
      lastSeenTimestampMs: Date.parse(now),
    }],
  }));
});

test('top bar exposes the four readiness checks', async ({ page }) => {
  await page.goto('/admin/app/dashboard');

  const trigger = page.getByRole('button', { name: '服务就绪状态：降级' });
  await expect(trigger).toBeVisible();
  await expect(trigger.locator('.status-dot')).toHaveCount(4);
  await trigger.click();

  const details = page.getByLabel('服务就绪检查详情');
  await expect(details).toContainText('Segment 存储');
  await expect(details).toContainText('WAL');
  await expect(details).toContainText('Chat provider');
  await expect(details).toContainText('Embedding provider');
  await expect(details).toContainText('chat.api_key_missing');
});

test('monitoring shows instance readiness and model probes without the full exporter', async ({ page }) => {
  await page.route('**/healthz/live', (route) => json(route, { status: 'Healthy', entries: {} }));
  await page.route('**/metrics', (route) => route.fulfill({ body: 'sonnetdb_uptime_seconds 60\n', contentType: 'text/plain' }));
  const completed = Math.floor(Date.parse(now) / 1000);
  const probe = (model: string, status: number, lastCompletedUnixSeconds: number | null, scope = database) =>
    ({ model, database: scope, status, lastCompletedUnixSeconds });
  await page.route('**/v1/diagnostics/model-probes', (route) => json(route, {
    enabled: true,
    intervalSeconds: 60,
    rows: [
      probe('timeseries', 1, completed),
      probe('relational', 0, completed),
      probe('kv', -2, completed),
      probe('document', -2, null),
      probe('mq', -1, null, ''),
    ],
  }));
  await page.goto('/admin/app/monitoring');
  await expect(page.getByText('当前使用基础指标集')).toBeVisible();
  const health = page.getByLabel('模型探测结果');
  await expect(health.getByRole('row', { name: /时序.*通过/ })).toBeVisible();
  await expect(health.getByRole('row', { name: /关系表.*失败/ })).toBeVisible();
  await expect(health.getByRole('row', { name: /KV.*无数据/ })).toBeVisible();
  await expect(health.getByRole('row', { name: /JSON 文档.*等待首次探测/ })).toBeVisible();
  await expect(health.getByRole('row', { name: /SonnetMQ.*服务器实例.*未配置/ })).toBeVisible();
  await expect(page.getByText('服务就绪').filter({ hasText: '降级' }).last()).toBeVisible();
});

const workbenches = [
  { tool: '', testId: 'workbench-sql', identity: 'SELECT * FROM sensor_readings' },
  { tool: 'measurement', testId: 'workbench-measurement', identity: 'sensor_readings' },
  { tool: 'table', testId: 'workbench-table', identity: 'orders' },
  { tool: 'document', testId: 'workbench-document', identity: 'device_profiles' },
  { tool: 'kv', testId: 'workbench-kv', identity: 'sessions' },
  { tool: 'mq', testId: 'workbench-mq', identity: 'telemetry.raw' },
  { tool: 'vector', testId: 'workbench-vector', identity: 'sensor_readings.embedding' },
  { tool: 'fulltext', testId: 'workbench-fulltext', identity: 'device_profiles.profile_text' },
  { tool: 'bucket', testId: 'workbench-bucket', identity: 'inspection-media' },
  { tool: 'graph', testId: 'workbench-graph', identity: 'plant_topology' },
] as const;

for (const workbench of workbenches) {
  test(`${workbench.testId} renders through the shared management contracts`, async ({ page }) => {
    const query = workbench.tool ? `?tool=${workbench.tool}` : '';
    await page.goto(`/admin/app/sql${query}`);

    const surface = page.getByTestId(workbench.testId);
    await expect(surface).toBeVisible();
    await expect(surface).toContainText(workbench.identity);
    if (workbench.tool === '') {
      const editor = surface.locator('.editor-shell');
      const resultRegion = surface.getByTestId('sql-result-region');
      await expect(editor).toBeVisible();
      await expect(resultRegion).toBeVisible();
      const editorBox = await editor.boundingBox();
      const resultBox = await resultRegion.boundingBox();
      expect(editorBox).not.toBeNull();
      expect(resultBox).not.toBeNull();
      expect(resultBox!.y).toBeGreaterThanOrEqual(editorBox!.y + editorBox!.height - 1);

      await surface.getByRole('button', { name: 'Run', exact: true }).click();
      await expect(resultRegion.locator('.workbench-section-tab.is-active')).toHaveText('表格');
      await expect(resultRegion).toContainText('line-01');
      await expect(editor).toBeVisible();

      await page.getByTitle('查看结果').click();
      await expect(resultRegion).toBeVisible();
      await expect(page.locator('[data-workbench-result-drawer]')).toHaveCount(0);
    }
    if (process.env.SONNETDB_CAPTURE_M29 === '1') {
      await captureM29(page, `default-${workbench.tool || 'sql'}`);
    }
    const explorer = page.locator('.schema-sidebar');
    await expect(explorer).toContainText(database);
    if (!(await explorer.getByText('KV Keyspaces', { exact: true }).isVisible())) {
      await explorer.locator('.schema-database-node', { hasText: database }).locator('.schema-item__caret').click();
    }
    await expect(explorer).toContainText('KV Keyspaces');
    await expect(explorer).toContainText('MQ Topics');
    await expect(explorer).toContainText('Buckets');

    if (process.env.SONNETDB_CAPTURE_DOCS === '1' && workbench.tool === 'mq') {
      await page.screenshot({
        path: resolve(process.cwd(), '../docs/assets/management-workbench-mq.png'),
        fullPage: true,
      });
    }
  });
}

test('Graph workbench renders a nonblank topology and enforces staged maintenance approval', async ({ page }) => {
  await page.goto('/admin/app/sql?tool=graph');
  const surface = page.getByTestId('workbench-graph');
  await expect(surface).toContainText('3 vertices');
  await expect(surface).toContainText('2 edges');

  const canvas = surface.locator('.graph-canvas canvas');
  await expect(canvas).toBeVisible();
  await expect.poll(async () => canvas.evaluate((element) => {
    const context = (element as HTMLCanvasElement).getContext('2d');
    if (!context) return 0;
    const pixels = context.getImageData(0, 0, element.width, element.height).data;
    let colored = 0;
    for (let index = 0; index < pixels.length; index += 4) {
      if (pixels[index + 3] > 0 && (pixels[index] < 245 || pixels[index + 1] < 245 || pixels[index + 2] < 245)) colored += 1;
    }
    return colored;
  })).toBeGreaterThan(100);

  if (process.env.SONNETDB_CAPTURE_M40 === '1') await captureM40(page, 'graph-workbench-desktop');

  await surface.locator('.workbench-section-tabs').getByRole('button', { name: /Schema & diagnostics/u }).click();
  await expect(surface).toContainText('Label 基数');
  await expect(surface).toContainText('server_sql_diagnostics');

  await surface.locator('.workbench-section-tabs').getByRole('button', { name: /Maintenance/u }).click();
  await surface.getByRole('button', { name: '预览并暂存' }).click();
  let approval = page.locator('.write-approval');
  await approval.getByRole('checkbox').check();
  await approval.getByRole('button', { name: /确认执行 1 项高风险操作/u }).click();
  await expect(surface).toContainText('36600000-0000-0000-0000-000000000099');

  await surface.getByRole('button', { name: '批准并执行' }).click();
  approval = page.locator('.write-approval');
  await approval.getByRole('checkbox').check();
  await approval.getByRole('button', { name: /确认执行 1 项高风险操作/u }).click();
  await expect(surface).toContainText('completed');
});

test('Graph canvas remains usable at a mobile viewport', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await page.goto('/admin/app/sql?tool=graph');
  const surface = page.getByTestId('workbench-graph');
  await expect(surface.locator('.graph-canvas canvas')).toBeVisible();
  await expect(page.locator('html')).not.toHaveCSS('overflow-x', 'scroll');
  if (process.env.SONNETDB_CAPTURE_M40 === '1') await captureM40(page, 'graph-workbench-mobile');
});

const taskViews = [
  { tool: 'measurement', testId: 'workbench-measurement', tab: '文件导入', content: 'Measurement 文件导入' },
  { tool: 'table', testId: 'workbench-table', tab: '设计器', content: 'Create table' },
  { tool: 'document', testId: 'workbench-document', tab: 'Validator', content: 'Sample precheck' },
  { tool: 'document', testId: 'workbench-document', tab: '更新', content: '局部更新' },
  { tool: 'document', testId: 'workbench-document', tab: '索引', content: '索引设计器' },
  { tool: 'document', testId: 'workbench-document', tab: 'Change Feed', content: '7 天保留' },
  { tool: 'kv', testId: 'workbench-kv', tab: '批量操作', content: 'Batch operations' },
  { tool: 'mq', testId: 'workbench-mq', tab: '消息', content: 'Message inspector' },
  { tool: 'vector', testId: 'workbench-vector', tab: '索引参数', content: 'Index parameters' },
  { tool: 'vector', testId: 'workbench-vector', tab: '数据编辑 / 导入', content: '点级编辑、文件导入' },
  { tool: 'fulltext', testId: 'workbench-fulltext', tab: 'Analyzer', content: 'Analyzer preview' },
  { tool: 'fulltext', testId: 'workbench-fulltext', tab: '数据导入', content: '独立全文数据导入' },
  { tool: 'bucket', testId: 'workbench-bucket', tab: '治理', content: 'Lifecycle' },
] as const;

for (const taskView of taskViews) {
  test(`${taskView.testId} opens the ${taskView.tab} task view`, async ({ page }) => {
    await page.goto(`/admin/app/sql?tool=${taskView.tool}`);
    const surface = page.getByTestId(taskView.testId);
    await surface.locator('.workbench-section-tabs').getByRole('button', { name: taskView.tab, exact: true }).click();
    await expect(surface).toContainText(taskView.content);
    if (process.env.SONNETDB_CAPTURE_M29 === '1') {
      await captureM29(page, `task-${taskView.tool}`);
    }
  });
}

test('Relation designer limits ROWVERSION only in ALTER COLUMN options', async ({ page }) => {
  await page.goto('/admin/app/sql?tool=table');
  const surface = page.getByTestId('workbench-table');
  await surface.locator('.workbench-section-tabs').getByRole('button', { name: '设计器', exact: true }).click();

  const expectations = [
    { operation: 'Alter column', includesRowVersion: false },
    { operation: 'Rename column', includesRowVersion: true },
    { operation: 'Drop column', includesRowVersion: true },
  ] as const;

  for (const expectation of expectations) {
    const operation = surface.locator('.schema-designer__operation')
      .filter({ hasText: expectation.operation });
    await operation.locator('.n-base-selection').first().click();

    const menu = page.locator('.n-base-select-menu:visible');
    await expect(menu).toBeVisible();
    if (expectation.includesRowVersion) {
      await expect(menu).toContainText('version · INT64');
    } else {
      await expect(menu).not.toContainText('version · INT64');
    }

    await page.keyboard.press('Escape');
    await expect(menu).not.toBeVisible();
  }
});

test('Relation designer preserves signed 64-bit integer defaults exactly', async ({ page }) => {
  await page.goto('/admin/app/sql?tool=table');
  const surface = page.getByTestId('workbench-table');
  await surface.locator('.workbench-section-tabs').getByRole('button', { name: '设计器', exact: true }).click();

  const operation = surface.getByTestId('alter-column-operation');
  await operation.getByLabel('Alter column type').click();
  await page.locator('.n-base-select-option').filter({ hasText: /^INT$/ }).click();
  await operation.getByLabel('Alter column default action').click();
  await page.locator('.n-base-select-option').filter({ hasText: 'Set default' }).click();
  await operation.getByLabel('Alter column default value').fill('9007199254740993');
  await operation.getByRole('button', { name: 'Stage', exact: true }).click();

  await expect(surface.locator('.schema-designer__sql')).toContainText(
    'ALTER TABLE orders ALTER COLUMN status TYPE INT NOT NULL SET DEFAULT 9007199254740993;',
  );
});

test('Document update preview and change feed viewer render server results', async ({ page }) => {
  await page.goto('/admin/app/sql?tool=document');
  const surface = page.getByTestId('workbench-document');

  await surface.locator('.workbench-section-tabs').getByRole('button', { name: '更新', exact: true }).click();
  await surface.getByRole('button', { name: '生成预览', exact: true }).click();
  await expect(surface).toContainText('1 matched · 1 changed');
  await expect(surface).toContainText('Before');
  await expect(surface).toContainText('After');
  await expect(surface).toContainText('active');

  await surface.locator('.workbench-section-tabs').getByRole('button', { name: 'Change Feed', exact: true }).click();
  await surface.getByRole('button', { name: '开始监听', exact: true }).click();
  await expect(surface).toContainText('#12');
  await expect(surface).toContainText('device-001');
  await expect(surface).toContainText('maintenance');
});

test('Document import reports batch progress and stops before the next batch', async ({ page }) => {
  let batches = 0;
  let firstImportedId = '';
  await page.route(`**/v1/db/${database}/documents/device_profiles/bulk-write`, async (route) => {
    batches += 1;
    const body = route.request().postDataJSON() as {
      operations?: Array<{ id?: string }>;
      requestId?: string;
    };
    const operations = body.operations ?? [];
    firstImportedId = operations[0]?.id ?? '';
    await new Promise((resolveDelay) => setTimeout(resolveDelay, 800));
    await json(route, {
      collection: 'device_profiles',
      inserted: Math.max(0, operations.length - 1),
      matched: 0,
      modified: 0,
      deleted: 0,
      items: operations.map((operation, index) => ({
        index,
        operation: 'insertOne',
        id: operation.id,
        status: index === 0 ? 'failed' : 'succeeded',
        inserted: index === 0 ? 0 : 1,
        matched: 0,
        modified: 0,
        deleted: 0,
        error: index === 0 ? { index, id: operation.id, code: 'duplicate_key', message: 'duplicate id', severity: 'error' } : null,
      })),
      errors: [{ index: 0, id: operations[0]?.id, code: 'duplicate_key', message: 'duplicate id', severity: 'error' }],
      requestId: body.requestId,
      replayed: false,
      committed: true,
    });
  });

  await page.goto('/admin/app/sql?tool=document');
  const surface = page.getByTestId('workbench-document');
  await surface.locator('.workbench-section-tabs').getByRole('button', { name: '导入 / 导出', exact: true }).click();
  const documents = Array.from({ length: 101 }, (_, index) => JSON.stringify({
    _id: index === 0 ? { $oid: '64b64c2032f9a13f4c8e0001' } : `device-${index}`,
    value: index,
  }));
  await surface.getByPlaceholder('JSON array, JSONL, or { id, document } items').fill(documents.join('\n'));
  await surface.getByRole('button', { name: 'Stage import', exact: true }).click();

  const approval = page.getByRole('dialog', { name: 'Document operation batch' });
  await approval.getByRole('button', { name: '确认执行 1 项操作', exact: true }).click();
  await approval.getByRole('button', { name: '停止后续批次', exact: true }).click();

  await expect(surface).toContainText('100 / 101 documents · 已停止');
  await expect(surface).toContainText('duplicate_key');
  expect(firstImportedId).toBe('64b64c2032f9a13f4c8e0001');
  expect(batches).toBe(1);
});

test('Measurement import validates and opens shared approval', async ({ page }) => {
  await page.goto('/admin/app/sql?tool=measurement');
  const surface = page.getByTestId('workbench-measurement');
  await surface.locator('.workbench-section-tabs').getByRole('button', { name: '文件导入', exact: true }).click();
  await surface.getByPlaceholder('粘贴 CSV、JSON 数组或 JSONL 数据').fill([
    'time,device_id,temperature',
    '1783737600000,line-01,22.5',
    '1783737601000,line-01,22.8',
  ].join('\n'));
  await surface.getByRole('button', { name: '解析', exact: true }).click();
  await expect(surface).toContainText('2 行 · 3 个源列');
  await surface.getByRole('button', { name: '暂存导入', exact: true }).click();
  const approval = page.getByRole('dialog', { name: 'Measurement import' });
  await expect(approval).toBeVisible();
  await expect(approval).toContainText('INSERT 2 POINTS INTO sensor_readings');
});

test('Vector workbench validates VECTOR data and stages measurement import', async ({ page }) => {
  await page.goto('/admin/app/sql?tool=vector');
  const surface = page.getByTestId('workbench-vector');
  await surface.locator('.workbench-section-tabs').first().getByRole('button', { name: '数据编辑 / 导入', exact: true }).click();
  const measurement = surface.getByTestId('workbench-measurement');
  await measurement.locator('.workbench-section-tabs').getByRole('button', { name: '文件导入', exact: true }).click();
  await measurement.getByPlaceholder('粘贴 CSV、JSON 数组或 JSONL 数据').fill([
    'time,device_id,temperature,embedding',
    '1783737600000,line-01,22.5,"[0.1,0.2,0.3]"',
  ].join('\n'));
  await measurement.getByRole('button', { name: '解析', exact: true }).click();
  await measurement.getByRole('button', { name: '暂存导入', exact: true }).click();
  const approval = page.getByRole('dialog', { name: 'Measurement import' });
  await expect(approval).toContainText('INSERT 1 POINTS INTO sensor_readings');
  const batchRequest = page.waitForRequest((request) => request.url().endsWith(`/v1/db/${database}/sql/batch`));
  await approval.getByRole('button', { name: '确认执行 1 项操作', exact: true }).click();
  const payload = (await batchRequest).postDataJSON() as { statements: Array<{ sql: string }> };
  expect(payload.statements[0].sql).toContain('[0.1, 0.2, 0.3]');
});

test('KV round-trip export can be staged back from its JSONL contract', async ({ page }) => {
  await page.goto('/admin/app/sql?tool=kv');
  const surface = page.getByTestId('workbench-kv');
  const downloadPromise = page.waitForEvent('download');
  await surface.getByRole('button', { name: '导出 round-trip', exact: true }).click();
  const download = await downloadPromise;
  expect(download.suggestedFilename()).toContain('.kv.jsonl');

  await surface.locator('input[type=file]').setInputFiles({
    name: 'sessions.kv.jsonl',
    mimeType: 'application/x-ndjson',
    buffer: Buffer.from(JSON.stringify({ format: 'sonnetdb-kv-v1', key: 'device:002', valueBase64: 'b25saW5l', expiresAtUtc: null }) + '\n'),
  });
  const approval = page.getByRole('dialog', { name: 'KV operation batch' });
  await expect(approval).toContainText('sessions.kv.jsonl');
  await expect(approval).toContainText('entries=1');
});

test('MQ JSONL file import stages messages in file order', async ({ page }) => {
  await page.goto('/admin/app/sql?tool=mq');
  const surface = page.getByTestId('workbench-mq');
  await surface.locator('input[type=file]').setInputFiles({
    name: 'telemetry.jsonl',
    mimeType: 'application/x-ndjson',
    buffer: Buffer.from([
      JSON.stringify({ topic: 'telemetry.raw', payload: { temperature: 23.5 }, headers: { source: 'import' } }),
      JSON.stringify({ topic: 'telemetry.raw', payloadBase64: 'b2s=', headers: {} }),
    ].join('\n')),
  });
  const approval = page.getByRole('dialog', { name: 'SonnetMQ staged operations' });
  await expect(approval).toContainText('确认执行 2 项操作');
  await expect(approval).toContainText('telemetry.raw');
});

test('FullText workbench stages independent JSONL import for the indexed collection', async ({ page }) => {
  await page.goto('/admin/app/sql?tool=fulltext');
  const surface = page.getByTestId('workbench-fulltext');
  await surface.locator('.workbench-section-tabs').getByRole('button', { name: '数据导入', exact: true }).click();
  await surface.getByPlaceholder('{"_id":"doc-1","title":"Pump alarm","body":"..."}').fill([
    JSON.stringify({ _id: 'doc-1', name: 'Pump 01', notes: 'North station alarm' }),
    JSON.stringify({ _id: 'doc-2', name: 'Fan 02', notes: 'Inspection complete' }),
  ].join('\n'));
  await surface.getByRole('button', { name: '解析并暂存', exact: true }).click();
  const approval = page.getByRole('dialog', { name: 'FullText document import' });
  await expect(approval).toContainText('factory.device_profiles');
  await expect(approval).toContainText('2 documents');
});

test('Measurement import can stop after the active batch and resume remaining points', async ({ page }) => {
  await page.route(`**/v1/db/${database}/sql/batch`, async (route) => {
    await new Promise((resolveDelay) => setTimeout(resolveDelay, 800));
    await ndjson(route);
  });
  await page.goto('/admin/app/sql?tool=measurement');
  const surface = page.getByTestId('workbench-measurement');
  await surface.locator('.workbench-section-tabs').getByRole('button', { name: '文件导入', exact: true }).click();
  const rows = Array.from({ length: 101 }, (_, index) => `${1783737600000 + index},line-01,${22 + index / 10}`);
  await surface.getByPlaceholder('粘贴 CSV、JSON 数组或 JSONL 数据').fill([
    'time,device_id,temperature',
    ...rows,
  ].join('\n'));
  await surface.getByRole('button', { name: '解析', exact: true }).click();
  await surface.getByRole('button', { name: '暂存导入', exact: true }).click();
  const approval = page.getByRole('dialog', { name: 'Measurement import' });
  await approval.getByRole('button', { name: '确认执行 1 项操作', exact: true }).click();
  await approval.getByRole('button', { name: '停止后续批次', exact: true }).click();
  await expect(approval).toContainText('1 remaining points');
  await expect(approval).toContainText('INSERT 1 POINTS INTO sensor_readings');
});

test('target monitor supports one Measurement and one relation table', async ({ page }) => {
  await page.goto('/admin/app/sql?tool=measurement');
  const surface = page.getByTestId('workbench-measurement');
  await surface.locator('.workbench-section-tabs').getByRole('button', { name: '实时监控', exact: true }).click();
  await surface.getByRole('button', { name: '开始', exact: true }).click();
  await expect(surface).toContainText('LIVE');
  await expect(surface).toContainText('单 Measurement');
  await surface.getByText('关系表', { exact: true }).click();
  await expect(surface).toContainText('单关系表');
  await expect(surface).toContainText('orders');
  if (process.env.SONNETDB_CAPTURE_M29 === '1') await captureM29(page, 'monitor-measurement-table');
});

test('Measurement correction refuses a tombstoned identity rewrite', async ({ page }) => {
  await page.goto('/admin/app/sql?tool=measurement');
  const surface = page.getByTestId('workbench-measurement');
  await surface.getByRole('button', { name: '校正', exact: true }).click();
  await surface.getByRole('button', { name: '暂存校正', exact: true }).click();
  await expect(surface).toContainText('校正必须改变 time 或至少一个 TAG');
});

test('Measurement workbench remains operable at the narrow desktop breakpoint', async ({ page }) => {
  await page.setViewportSize({ width: 800, height: 900 });
  await page.goto('/admin/app/sql?tool=measurement');
  const collapseExplorer = page.getByTitle('收起资源浏览器');
  if (await collapseExplorer.isVisible()) await collapseExplorer.click();
  const surface = page.getByTestId('workbench-measurement');
  await expect(surface.locator('.workbench-section-tabs')).toBeVisible();
  await expect(surface.getByRole('button', { name: '新增数据点', exact: true })).toBeVisible();
  await expect(page.locator('html')).not.toHaveCSS('overflow-x', 'scroll');
  if (process.env.SONNETDB_CAPTURE_M29 === '1') await captureM29(page, 'responsive-measurement-800');
});

test('MQ message inspector remains usable at the compact desktop breakpoint', async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 800 });
  await page.goto('/admin/app/sql?tool=mq');
  const surface = page.getByTestId('workbench-mq');
  await surface.locator('.workbench-section-tabs').getByRole('button', { name: '消息', exact: true }).click();
  await expect(surface).toContainText('Message inspector');
  await expect(page.locator('html')).not.toHaveCSS('overflow-x', 'scroll');
  if (process.env.SONNETDB_CAPTURE_M29 === '1') await captureM29(page, 'responsive-mq-1280');
});

test('KV browser keeps its task navigation at the narrow desktop breakpoint', async ({ page }) => {
  await page.setViewportSize({ width: 800, height: 900 });
  await page.goto('/admin/app/sql?tool=kv');
  const collapseExplorer = page.getByTitle('收起资源浏览器');
  if (await collapseExplorer.isVisible()) await collapseExplorer.click();
  const surface = page.getByTestId('workbench-kv');
  await expect(surface.locator('.workbench-section-tabs')).toBeVisible();
  await expect(surface.locator('.workbench-section-tabs').getByRole('button', { name: '浏览器', exact: true })).toBeVisible();
  if (process.env.SONNETDB_CAPTURE_M29 === '1') await captureM29(page, 'responsive-kv-800');
});

test('staged KV write opens the shared approval modal', async ({ page }) => {
  await page.goto('/admin/app/sql?tool=kv');
  const surface = page.getByTestId('workbench-kv');
  await surface.locator('.workbench-section-tabs').getByRole('button', { name: '批量操作', exact: true }).click();
  await surface.getByRole('button', { name: 'Stage set', exact: true }).click();
  const approval = page.getByRole('dialog', { name: 'KV operation batch' });
  await expect(approval).toBeVisible();
  await expect(approval).toContainText('暂存预览');
  await expect(approval).toContainText('factory.sessions');
  await expect(approval).toContainText('entries=1');
  if (process.env.SONNETDB_CAPTURE_M29 === '1') await captureM29(page, 'shared-write-approval');
});

test('workspace header opens the filtered history drawer', async ({ page }) => {
  await page.goto('/admin/app/sql?tool=table');
  await page.getByTitle('查看工作台历史').click();
  const drawer = page.locator('.workbench-history');
  await expect(drawer).toBeVisible();
  await expect(drawer.getByPlaceholder('筛选操作、对象或命令')).toBeVisible();
  await expect(drawer).toContainText('条记录');
});

test('SQL workspace opens slow query and Top-N diagnostics', async ({ page }) => {
  await page.goto('/admin/app/sql');
  await page.getByTitle('查看慢查询与 Top-N').click();

  const drawer = page.locator('.query-diagnostics');
  await expect(drawer).toBeVisible();
  await expect(drawer).toContainText('12.48 s');
  await expect(drawer).toContainText('7f21e18e761adb83');

  await drawer.getByText('Top-N', { exact: true }).click();
  await expect(drawer).toContainText('1 个指纹 · 7 条样本');
  await expect(drawer).toContainText('18.60 s');
  await expect(drawer).toContainText('1');
});

test('Studio bridge exposes native server controls and disk connection library', async ({ page }) => {
  await mockStudioBridge(page);
  const manifestRequest = page.waitForRequest((request) => request.url().endsWith('/studio-bridge/manifest'));
  await page.goto('/admin/app/sql');

  expect((await manifestRequest).headers()['x-sonnetdb-studio-bridge-token']).toBe('studio-e2e-token');
  expect(page.url()).not.toContain('studioBridge');
  const browserStorage = await page.evaluate(() => ({
    cookie: document.cookie,
    local: Object.entries(localStorage),
    session: Object.entries(sessionStorage),
  }));
  const storageKeys = [...browserStorage.local, ...browserStorage.session].map(([key]) => key);
  expect(storageKeys).not.toContain('sndb.studio.bridge.url');
  expect(storageKeys).not.toContain('sndb.studio.bridge.token');
  expect(JSON.stringify(browserStorage)).not.toContain('studio-e2e-token');
  expect(JSON.stringify(browserStorage)).not.toContain('http://127.0.0.1:54980/studio-bridge');

  const nativeControls = page.locator('.native-bridge-controls');
  await expect(nativeControls).toBeVisible();
  await expect(nativeControls).toContainText('Studio 运行中');
  await expect(nativeControls).not.toContainText('宿主身份不可确认');
  await expect(nativeControls.getByRole('button', { name: 'Health' })).toBeVisible();
  await expect(nativeControls.getByRole('button', { name: 'Stop' })).toBeVisible();
  await expect(page.getByRole('button', { name: 'Studio profile' })).toBeVisible();

  await nativeControls.getByTitle('配置本地 Server').click();
  const settings = page.locator('.native-server-settings');
  await expect(settings.getByRole('textbox')).toHaveValue('C:\\SonnetDB\\Studio\\data');
  await settings.getByRole('button', { name: '浏览' }).click();
  await expect(settings.getByRole('textbox')).toHaveValue('D:\\SonnetDB\\factory-data');

  if (process.env.SONNETDB_CAPTURE_DOCS === '1') {
    await page.screenshot({
      path: resolve(process.cwd(), '../docs/assets/studio-native-bridge.png'),
      fullPage: true,
    });
  }
  if (process.env.SONNETDB_CAPTURE_M29 === '1') await captureM29(page, 'studio-bridge');
});

test('Studio opens an existing embedded database directory from the workspace', async ({ page }) => {
  await mockStudioBridge(page, false);
  await page.goto('/admin/app/sql');

  await expect(page.getByTestId('studio-managed-state').first()).toHaveText('Studio 已停止');
  await page.getByTitle('配置本地 Server').click();
  const request = page.waitForRequest((item) => item.url().endsWith('/server/open-embedded'));
  await page.getByRole('button', { name: '打开已有嵌入式数据库' }).click();

  expect((await request).postDataJSON()).toEqual({ path: 'D:\\SonnetDB\\factory-data' });
  await expect(page.locator('.native-server-settings')).toContainText('D:\\SonnetDB\\factory-data');
  await expect(page.locator('.connection-button')).toContainText('Managed Local');
});

test('Studio desktop menu actions drive the shared SQL workbench', async ({ page }) => {
  await mockStudioBridge(page);
  await page.goto('/admin/app/sql');

  const tabs = page.getByRole('tab');
  const initialTabCount = await tabs.count();
  await dispatchStudioAction(page, 'query.new');
  await expect(tabs).toHaveCount(initialTabCount + 1);

  await dispatchStudioAction(page, 'file.open');
  await expect(page.getByRole('tab', { name: /factory-query\.sql/u })).toBeVisible();
  await expect(page.locator('.cm-content')).toContainText('SELECT * FROM factory_metrics');

  const saveRequest = page.waitForRequest((request) => request.url().endsWith('/dialogs/save-file'));
  await dispatchStudioAction(page, 'file.save');
  expect((await saveRequest).postDataJSON()).toMatchObject({
    content: 'SELECT * FROM factory_metrics LIMIT 50;',
  });

  await dispatchStudioAction(page, 'view.history');
  await expect(page.locator('.workbench-history')).toBeVisible();
});

test('connection library reports per-profile health state', async ({ page }) => {
  await page.goto('/admin/app/sql');
  await page.getByTitle('检查全部连接健康状态').click();
  await page.locator('.connection-button').click();
  await expect(page.getByText(/Managed Local.*健康.*ms/u)).toBeVisible();
});

test('object workbench restores a persisted multipart session and parts', async ({ page }) => {
  await page.goto('/admin/app/sql?tool=bucket');
  const surface = page.getByTestId('workbench-bucket');
  await surface.locator('.workbench-section-tabs').getByRole('button', { name: 'Multipart', exact: true }).click();
  await surface.locator('.n-base-selection').filter({ hasText: '选择服务器上的 Multipart 会话' }).click();
  await page.getByText(/captures\/line-1\.bin · 2 parts · active/u).click();
  await expect(surface).toContainText('mpu_e2e_resume');
  await expect(surface).toContainText('2 parts');
  await expect(surface.locator('tbody tr')).toHaveCount(2);
});

test('object workbench configures and searches semantic images', async ({ page }) => {
  await page.goto('/admin/app/sql?tool=bucket');
  const surface = page.getByTestId('workbench-bucket');
  await surface.locator('.workbench-section-tabs').getByRole('button', { name: '图片语义', exact: true }).click();

  await expect(surface).toContainText('异步摄取与缩略图');
  await expect(surface).toContainText('usearch');
  await expect(surface).toContainText('siglip2-onnx');
  await expect(surface.getByText('异步语义摄取', { exact: true })).toBeVisible();
  await expect(surface.getByText('生成 WebP 缩略图', { exact: true })).toBeVisible();

  await surface.getByPlaceholder('例如：夜间车道上的红色重型卡车').fill('红色重型卡车');
  await surface.getByRole('button', { name: '执行检索', exact: true }).click();
  await expect(surface).toContainText('captures/line-1.jpg');
  await expect(surface).toContainText('1 / 24 candidates');
  await expect(surface).toContainText('exact-filtered');
  if (process.env.SONNETDB_CAPTURE_M35 === '1') {
    await captureM35(page, 'semantic-images-desktop');
    await surface.locator('.object-semantic-section').evaluate((element) => {
      element.scrollTop = element.scrollHeight;
    });
    await captureM35(page, 'semantic-images-results-desktop');
  }
});

test('semantic image workbench remains usable at the narrow desktop breakpoint', async ({ page }) => {
  await page.setViewportSize({ width: 800, height: 900 });
  await page.goto('/admin/app/sql?tool=bucket');
  const collapseExplorer = page.getByTitle('收起资源浏览器');
  if (await collapseExplorer.isVisible()) await collapseExplorer.click();
  const surface = page.getByTestId('workbench-bucket');
  await surface.locator('.workbench-section-tabs').getByRole('button', { name: '图片语义', exact: true }).click();
  await expect(surface.getByRole('button', { name: '执行检索', exact: true })).toBeVisible();
  await expect(page.locator('html')).not.toHaveCSS('overflow-x', 'scroll');
});

test('semantic image workbench fits a mobile viewport', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await page.goto('/admin/app/sql?tool=bucket');
  const surface = page.getByTestId('workbench-bucket');
  await surface.locator('.workbench-section-tabs').getByRole('button', { name: '图片语义', exact: true }).click();
  await expect(surface.getByRole('button', { name: '执行检索', exact: true })).toBeVisible();
  await expect(page.locator('html')).not.toHaveCSS('overflow-x', 'scroll');
  if (process.env.SONNETDB_CAPTURE_M35 === '1') await captureM35(page, 'semantic-images-mobile');
});

async function mockManagementContracts(page: Page): Promise<void> {
  await page.route('**/v1/**', async (route) => {
    const request = route.request();
    const url = new URL(request.url());
    const path = url.pathname;

    if (path === '/v1/setup/status') {
      return json(route, { needsSetup: false, suggestedServerId: 'sndb-e2e', serverId: 'sndb-e2e', organization: 'SonnetDB E2E', userCount: 1, databaseCount: 1 });
    }
    if (path === '/v1/semantic-search/status') {
      return json(route, {
        enabled: true,
        ready: true,
        provider: 'siglip2-onnx',
        profile: 'siglip2-so400m-patch14-384',
        dimensions: 1152,
        configuredBackend: 'auto',
        effectiveBackend: 'usearch',
        capabilities: ['text-to-image', 'image-to-image'],
        reason: null,
      });
    }
    if (path === '/v1/db') return json(route, { databases: [database] });
    if (path === `/v1/db/${database}/schema`) return json(route, schema);
    if (path === `/v1/db/${database}/kv/keyspaces`) return json(route, { keyspaces: ['sessions'] });
    if (path === `/v1/db/${database}/vector/indexes`) return json(route, { indexes: vectorIndexes });
    if (path === `/v1/db/${database}/fulltext/indexes`) return json(route, { indexes: fullTextIndexes });
    if (path === `/v1/db/${database}/mq/topics`) return json(route, { topics: mqTopics });
    if (path === `/v1/db/${database}/graphs`) return json(route, graphs);
    if (path === `/v1/db/${database}/graphs/plant_topology/operations/overview`) {
      return json(route, {
        graph: graphs[0], snapshotSequence: 41, vertexCount: 3, edgeCount: 2,
        labels: [{ labelId: 10, elementCount: 1 }, { labelId: 11, elementCount: 2 }, { labelId: 30, elementCount: 2 }],
        indexes: [{ elementType: 'vertex', labelId: 11, propertyId: 20, valueKind: 'string', entryCount: 2 }],
        degreeHistogram: [{ degree: 0, vertexCount: 2 }, { degree: 2, vertexCount: 1 }],
        slowTraversals: [{ timestampMs: Date.parse(now), fingerprint: 'graph-e2e', elapsedMs: 1240.5, rowCount: 3, accessPath: 'adjacency_index', fallbackReason: null, sql: 'SELECT * FROM GRAPH_TABLE(plant_topology)' }],
        slowTraversalSource: 'server_sql_diagnostics',
        capabilities: { schemaAndIndexes: true, degreeHistogram: true, slowTraversalDiagnostics: true, boundedVisualization: true, restrictedEditing: true, jsonImportExport: true, stagedMaintenance: true, audit: true },
      });
    }
    if (path === `/v1/db/${database}/graphs/plant_topology/operations/visualization`) {
      return json(route, { snapshotSequence: 41, truncated: false, vertices: graphVertices, edges: graphEdges });
    }
    if (path === `/v1/db/${database}/graphs/plant_topology/maintenance/stage`) {
      return json(route, graphApproval('staged'), 202);
    }
    if (path === `/v1/db/${database}/graphs/plant_topology/maintenance/36600000-0000-0000-0000-000000000099/approve`) {
      return json(route, { ...graphApproval('completed'), result: { action: 'RepairRebuild', isComplete: true, operationId: '36600000-0000-0000-0000-000000000088', phase: 'Completed', sequence: 42, scannedRecords: 5, repairedEntries: 0, removedEntries: 0, workUnits: 3 } });
    }
    if (path === `/v1/db/${database}/graphs/plant_topology/maintenance/audit`) {
      return json(route, { items: [graphApproval('completed'), graphApproval('staged')] });
    }
    if (path === `/v1/db/${database}/graphs/plant_topology/vertices/1`) return json(route, graphVertices[0]);
    if (path === `/v1/db/${database}/sql`) return ndjson(route);
    if (path === `/v1/db/${database}/sql/batch`) {
      const body = request.postDataJSON() as { statements?: Array<{ sql?: string }> } | null;
      // Only the existing Measurement/Vector child-import fixture is handled
      // here. Other model contracts retain their own explicit handlers.
      if (body?.statements?.length && body.statements.every((statement) => /\bsensor_readings\b/iu.test(statement.sql ?? ''))) return ndjson(route);
    }
    if (path === `/v1/db/${database}/documents/device_profiles/find`) {
      return json(route, {
        collection: 'device_profiles',
        documents: [{ id: 'device-001', document: { name: 'Pump 01', notes: 'North station' }, version: 2 }],
        count: 1,
        limit: 100,
        skip: 0,
        continuationToken: null,
        hasMore: false,
      });
    }
    if (path === `/v1/db/${database}/documents/device_profiles/count`) return json(route, { collection: 'device_profiles', count: 1 });
    if (path === `/v1/db/${database}/documents/device_profiles/update-preview`) {
      return json(route, {
        collection: 'device_profiles', matched: 1, changed: 1,
        documents: [{ id: 'device-001', version: 2, before: { name: 'Pump 01', status: 'idle' }, after: { name: 'Pump 01', status: 'active' }, isUpsert: false, changed: true }],
      });
    }
    if (path === `/v1/db/${database}/documents/device_profiles/change-feed`) {
      return json(route, {
        collection: 'device_profiles',
        changes: [{ sequence: 12, occurredAtUtc: now, operation: 'update', documentId: 'device-001', documentVersion: 8, before: { status: 'active' }, after: { status: 'maintenance' }, payloadTruncated: false }],
        resumeToken: 'e2e-resume-12', hasMore: false, latestSequence: 12, oldestAvailableSequence: 1, resumeTokenExpiresAtUtc: '2026-07-12T08:00:00Z',
      });
    }
    if (path === `/v1/db/${database}/documents/device_profiles/indexes/validate`) {
      return json(route, { collection: 'device_profiles', documentCount: 1, isConsistent: true, indexes: [] });
    }
    if (path === `/v1/db/${database}/kv/sessions/stats`) {
      return json(route, { totalKeys: 3, activeKeys: 3, expiredKeys: 0, expiringKeys: 1, nearestExpiresAtUtc: '2026-07-11T08:00:00Z' });
    }
    if (path === `/v1/db/${database}/kv/sessions/scan`) {
      return json(route, { entries: [{ key: 'device:001', value: 'eyJzdGF0dXMiOiJvbmxpbmUifQ==', version: 4, expiresAtUtc: null }], nextCursor: null, hasMore: false });
    }
    if (path === `/v1/db/${database}/mq/telemetry.raw/stats`) {
      return json(route, { topic: 'telemetry.raw', messageCount: 48, nextOffset: 48, consumerOffsets: { analytics: 44 } });
    }
    if (path === `/v1/db/${database}/mq/telemetry.raw/offsets`) {
      return json(route, { topic: 'telemetry.raw', nextOffset: 48, consumers: [{ consumerGroup: 'analytics', committedOffset: 44, lag: 4 }] });
    }
    if (path === `/v1/db/${database}/mq/telemetry.raw/retention`) {
      return json(route, { topic: 'telemetry.raw', retainedStartOffset: 0, retainedEndOffset: 47, retainedMessages: 48, trimmedBeforeOffset: 0, retentionMaxAgeSeconds: 86400, retentionMaxBytes: 1048576, retentionIntervalSeconds: 60, trimAcknowledgedMessages: true, ackRetentionMinOffsetDelta: 100, segmentMaxBytes: 65536, hotTailMaxBytes: 65536, segmentCacheSize: 4 });
    }
    if (path === `/v1/db/${database}/mq/telemetry.raw/browse`) {
      return json(route, { messages: [{ topic: 'telemetry.raw', offset: 47, timestampUtc: now, headers: { source: 'gateway-01' }, payload: 'eyJ0ZW1wZXJhdHVyZSI6MjMuNX0=' }] });
    }
    if (path === `/v1/db/${database}/s3` && url.search === '') return json(route, buckets);
    if (path === `/v1/db/${database}/s3/inspection-media`) return mockBucketRequest(route, url);
    if (path === `/v1/db/${database}/images/search/text`) {
      return json(route, {
        queryKind: 'text',
        profile: 'siglip2-so400m-patch14-384',
        backend: 'exact-filtered',
        searchMode: 'exact-filtered',
        candidateCount: 24,
        filteredCandidateCount: 1,
        hits: [{
          id: 'obj-e2e-line-1',
          score: 0.9231,
          distance: 0.0769,
          fileName: 'line-1.jpg',
          contentType: 'image/jpeg',
          sizeBytes: 2048,
          sha256: 'semantic-e2e-sha',
          sourceUri: null,
          contentUrl: `/v1/db/${database}/images/obj-e2e-line-1/content`,
          updatedUtc: now,
          sourceBucket: 'inspection-media',
          sourceKey: 'captures/line-1.jpg',
          sourceVersionId: 'v1',
          thumbnailUrl: null,
          metadata: { line: '1' },
          tags: { class: 'truck' },
        }],
      });
    }
    if (path === `/v1/db/${database}/images/obj-e2e-line-1/content`) {
      return route.fulfill({ status: 404, contentType: 'application/json', body: '{}' });
    }

    return json(route, { code: 'e2e_contract_not_mocked', message: `${request.method()} ${path}${url.search}` }, 501);
  });
}

async function mockStudioBridge(page: Page, running = true): Promise<void> {
  await page.addInitScript(({ endpointUrl, token }) => {
    const bootstrap = Object.freeze({ endpointUrl, token });
    sessionStorage.setItem('sndb.studio.bridge.url', endpointUrl);
    sessionStorage.setItem('sndb.studio.bridge.token', 'legacy-session-token');
    localStorage.setItem('sndb.studio.bridge.token', 'legacy-local-token');
    Object.defineProperty(globalThis, 'nativeWeb', {
      configurable: true,
      value: Object.freeze({
        invoke: async (handler: string) => {
          if (handler !== 'studio.bridge.bootstrap.request') throw new Error(`Unexpected native handler: ${handler}`);
          window.dispatchEvent(new CustomEvent('nativeWeb:studio.bridge.bootstrap', { detail: bootstrap }));
          return null;
        },
      }),
    });
  }, {
    endpointUrl: 'http://127.0.0.1:54980/studio-bridge',
    token: 'studio-e2e-token',
  });

  await page.route('http://127.0.0.1:54980/studio-bridge/**', async (route) => {
    const path = new URL(route.request().url()).pathname;
    const status = {
      isRunning: running, startedByStudio: running, healthy: running, processId: running ? 260 : null,
      url: 'http://127.0.0.1:5080', dataRoot: 'C:\\SonnetDB\\Studio\\data', error: null,
      processOwner: running ? 'studio' : 'none', lifecycleState: running ? 'running' : 'stopped', canStop: running,
    };
    if (path.endsWith('/manifest')) {
      return json(route, {
        mode: 'desktop',
        version: 'e2e',
        serverUrl: 'http://127.0.0.1:5080',
        managedServerUrl: 'http://127.0.0.1:5080',
        dataRoot: status.dataRoot,
        capabilities: ['dialogs.openFile', 'dialogs.saveFile', 'connections.diskLibrary', 'server.managedLocal', 'menu.native'],
        menu: [
          { id: 'query.new', label: 'New Query', command: 'query.new', group: 'File', shortcut: 'Ctrl+N' },
          { id: 'file.open', label: 'Open SQL...', command: 'dialogs.openFile', group: 'File', shortcut: 'Ctrl+O' },
          { id: 'file.save', label: 'Save SQL As...', command: 'dialogs.saveFile', group: 'File', shortcut: 'Ctrl+S' },
        ],
        managedServer: status,
      });
    }
    if (path.endsWith('/connections')) {
      return json(route, {
        profiles: [{ id: 'studio-profile', name: 'Studio profile', kind: 'remote', baseUrl: '/', defaultDatabase: database, tokenMode: 'current-session', createdAt: 1, updatedAt: 1,
          identity: { host: 'studio-desktop', profileId: 'studio-profile', baseUrl: '/', database } }],
        activeProfileId: 'studio-profile',
        activeDatabase: database,
        activeIdentity: { host: 'studio-desktop', profileId: 'studio-profile', baseUrl: '/', database },
      });
    }
    if (path.endsWith('/server/status')) return json(route, status);
    if (path.endsWith('/dialogs/open-file')) {
      return json(route, { canceled: false, fileName: 'factory-query.sql', content: 'SELECT * FROM factory_metrics LIMIT 50;', error: null });
    }
    if (path.endsWith('/dialogs/save-file')) {
      return json(route, { canceled: false, fileName: 'D:\\Queries\\factory-query.sql', error: null });
    }
    if (path.endsWith('/dialogs/select-directory')) {
      return json(route, { canceled: false, path: 'D:\\SonnetDB\\factory-data', error: null });
    }
    if (path.endsWith('/server/open-embedded')) {
      running = true;
      return json(route, {
        ...status,
        isRunning: true, startedByStudio: true, healthy: true, processId: 260,
        processOwner: 'studio', lifecycleState: 'running', canStop: true,
        mountedDatabasePath: 'D:\\SonnetDB\\factory-data',
        mountedDatabaseName: database,
      });
    }
    return json(route, status);
  });
}

async function dispatchStudioAction(page: Page, id: string): Promise<void> {
  await page.evaluate((actionId) => {
    window.dispatchEvent(new CustomEvent('nativeWeb:studio.desktop-action', { detail: { id: actionId } }));
  }, id);
}

async function mockBucketRequest(route: Route, url: URL): Promise<void> {
  if (url.searchParams.has('uploads')) {
    return json(route, {
      bucket: 'inspection-media',
      maxUploads: 100,
      continuationToken: null,
      nextContinuationToken: null,
      isTruncated: false,
      uploads: [{
        upload: { bucket: 'inspection-media', key: 'captures/line-1.bin', uploadId: 'mpu_e2e_resume', contentType: 'application/octet-stream', initiatedUtc: now, expiresUtc: '2099-01-01T00:00:00Z', metadata: {}, tags: {} },
        status: 'active',
        parts: [
          { partNumber: 1, sizeBytes: 1024, eTag: 'etag-1', sha256: 'sha-1' },
          { partNumber: 2, sizeBytes: 2048, eTag: 'etag-2', sha256: 'sha-2' },
        ],
      }],
    });
  }
  if (url.searchParams.has('stats')) {
    return json(route, { bucket: 'inspection-media', currentObjectCount: 1, currentSizeBytes: 2048, objectVersionCount: 1, objectVersionSizeBytes: 2048, deleteMarkerCount: 0, multipartUploadCount: 0, multipartPartCount: 0, multipartPartSizeBytes: 0, quotaMaxSizeBytes: 10485760, quotaMaxObjectVersions: 1000, quotaRemainingSizeBytes: 10483712, quotaRemainingObjectVersions: 999 });
  }
  if (url.searchParams.has('semantic')) {
    if (route.request().method() === 'POST') {
      return json(route, { bucket: 'inspection-media', scannedObjects: 1, queuedObjects: 1, skippedObjects: 0 });
    }
    return json(route, {
      bucket: 'inspection-media',
      asyncIngestionEnabled: false,
      thumbnailEnabled: false,
      thumbnailMaxWidth: 320,
      thumbnailMaxHeight: 320,
      thumbnailQuality: 80,
      updatedUtc: now,
    });
  }
  if (url.searchParams.has('lifecycle')) return json(route, { bucket: 'inspection-media', expireCurrentAfterDays: 90, expireNoncurrentAfterDays: 30, expireDeleteMarkerAfterDays: 7, updatedUtc: now });
  if (url.searchParams.has('retention')) return json(route, { bucket: 'inspection-media', retainCurrentForDays: 30, retainNoncurrentForDays: 7, updatedUtc: now });
  if (url.searchParams.has('quota')) return json(route, { bucket: 'inspection-media', maxSizeBytes: 10485760, maxObjectVersions: 1000, updatedUtc: now });
  if (url.searchParams.has('policy')) return json(route, { bucket: 'inspection-media', policyJson: null, updatedUtc: now });
  if (url.searchParams.has('versions')) return json(route, { bucket: 'inspection-media', key: null, versions: [] });
  if (url.searchParams.has('audit')) return json(route, { bucket: 'inspection-media', entries: [] });
  return json(route, {
    bucket: 'inspection-media',
    prefix: '',
    maxKeys: 100,
    continuationToken: null,
    nextContinuationToken: null,
    isTruncated: false,
    objects: [],
  });
}

async function json(route: Route, body: unknown, status = 200): Promise<void> {
  await route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });
}

function graphApproval(state: string): Record<string, unknown> {
  return {
    approvalId: '36600000-0000-0000-0000-000000000099', occurredAtUtc: now,
    database, graph: 'plant_topology', action: 'RepairRebuild', state, principal: 'admin',
    expiresAtUtc: '2026-07-10T08:10:00Z', compactOnCompletion: false, maxWorkUnits: 64,
  };
}

async function ndjson(route: Route): Promise<void> {
  const request = route.request().postDataJSON() as { sql?: string; statements?: Array<{ sql?: string }> } | null;
  if (request?.statements?.length && request.statements.every((statement) => /\bsensor_readings\b/iu.test(statement.sql ?? ''))) {
    if (request.statements.length > 1000) throw new Error('Measurement fixture batch exceeded1000 statements.');
    await route.fulfill({ status: 200, contentType: 'application/x-ndjson', body: request.statements.map(() =>
      JSON.stringify({ type: 'end', rowCount: 0, recordsAffected: 1, elapsedMs: 1.2 })).join('\n') });
    return;
  }
  const isMeasurementQuery = /\bFROM\s+sensor_readings\b/iu.test(request?.sql ?? '');
  const columns = isMeasurementQuery
    ? ['time', 'device_id', 'temperature', 'embedding']
    : ['id', 'status', 'amount'];
  const row = isMeasurementQuery
    ? [1783737600000, 'line-01', 22.5, [0.1, 0.2, 0.3]]
    : [1001, 'ready', 42.5];
  await route.fulfill({
    status: 200,
    contentType: 'application/x-ndjson',
    body: [
      JSON.stringify({ type: 'meta', columns }),
      JSON.stringify(row),
      JSON.stringify({ type: 'end', rowCount: 1, recordsAffected: -1, elapsedMs: 1.2 }),
    ].join('\n'),
  });
}

async function captureM29(page: Page, name: string): Promise<void> {
  const directory = resolve(process.cwd(), '../output/playwright/m29-implementation');
  mkdirSync(directory, { recursive: true });
  await page.screenshot({ path: resolve(directory, `${name}.png`), fullPage: true });
}

async function captureM35(page: Page, name: string): Promise<void> {
  const directory = resolve(process.cwd(), '../output/playwright/semantic-images');
  mkdirSync(directory, { recursive: true });
  await page.screenshot({ path: resolve(directory, `${name}.png`), fullPage: true });
}

async function captureM40(page: Page, name: string): Promise<void> {
  const directory = resolve(process.cwd(), '../output/playwright/m40-graph-operations');
  mkdirSync(directory, { recursive: true });
  await page.screenshot({ path: resolve(directory, `${name}.png`), fullPage: true });
}
