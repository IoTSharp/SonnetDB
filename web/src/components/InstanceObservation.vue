<template>
  <n-card size="small" title="实例与模型状态" class="instance-observation">
    <template #header-extra>
      <n-button size="small" :loading="refreshing" @click="refresh">刷新状态</n-button>
    </template>

    <div class="instance-health" aria-live="polite">
      <span>进程 <n-tag size="small" :type="live.type">{{ live.label }}</n-tag></span>
      <span>服务就绪 <n-tag size="small" :type="ready.type">{{ ready.label }}</n-tag></span>
    </div>

    <n-alert v-if="probeError" type="warning" title="模型探测状态不可用">{{ probeError }}</n-alert>
    <n-alert v-else-if="snapshot?.enabled === false" type="info" title="模型探测未启用">
      可在服务端通过 <code>SonnetDBServer:Observability:ModelProbes</code> 配置只读探测。
    </n-alert>
    <template v-else-if="snapshot?.enabled">
      <n-data-table
        v-if="rows.length"
        aria-label="模型探测结果"
        :columns="columns"
        :data="rows"
        :row-key="row => row.key"
        :pagination="{ pageSize: 10 }"
        :scroll-x="560"
        size="small"
      />
      <n-empty v-else description="暂无模型探测数据" />
    </template>
  </n-card>
</template>

<script setup lang="ts">
import { computed, h, onBeforeUnmount, onMounted, ref } from 'vue';
import { NAlert, NButton, NCard, NDataTable, NEmpty, NTag, type DataTableColumns } from 'naive-ui';
import { loadReadiness, type HealthCheckStatus } from '@/api/health';
import { useAuthStore } from '@/stores/auth';

type StatusTag = { label: string; type: 'default' | 'success' | 'warning' | 'error' };
type ProbeRow = { model: string; database: string; status: number; lastCompletedUnixSeconds: number | null };
type ProbeSnapshot = { enabled: boolean; intervalSeconds: number; rows: ProbeRow[] };
type DisplayRow = ProbeRow & { key: string; modelLabel: string; state: StatusTag };

const healthLabels: Record<HealthCheckStatus | 'pending' | 'unreachable', StatusTag> = {
  healthy: { label: '正常', type: 'success' },
  degraded: { label: '降级', type: 'warning' },
  unhealthy: { label: '异常', type: 'error' },
  unknown: { label: '未知', type: 'default' },
  pending: { label: '等待检查', type: 'default' },
  unreachable: { label: '读取失败', type: 'warning' },
};
const modelLabels: Record<string, string> = {
  timeseries: '时序', relational: '关系表', kv: 'KV', document: 'JSON 文档',
  fulltext: '全文', vector: '向量', object: '对象', mq: 'SonnetMQ', graph: '原生属性图',
};

const auth = useAuthStore();
const live = ref(healthLabels.pending);
const ready = ref(healthLabels.pending);
const refreshing = ref(false);
const snapshot = ref<ProbeSnapshot | null>(null);
const probeError = ref('');
const dateFormat = new Intl.DateTimeFormat(undefined, { dateStyle: 'short', timeStyle: 'medium' });
let request: AbortController | undefined;
let timer: ReturnType<typeof setInterval> | undefined;

function probeState(row: ProbeRow): StatusTag {
  if (row.status === -1) return { label: '未配置', type: 'default' };
  if (row.lastCompletedUnixSeconds == null) return { label: '等待首次探测', type: 'default' };
  if (row.status === -2) return { label: '无数据', type: 'default' };
  if (row.status === 0) return { label: '失败', type: 'error' };
  if (row.status === 1) return { label: '通过', type: 'success' };
  return { label: '未知', type: 'default' };
}

const rows = computed<DisplayRow[]>(() => (snapshot.value?.rows ?? []).map(row => ({
  ...row,
  key: JSON.stringify([row.model, row.database]),
  modelLabel: modelLabels[row.model] ?? row.model,
  state: probeState(row),
})));

const columns: DataTableColumns<DisplayRow> = [
  { title: '模型', key: 'modelLabel' },
  { title: '作用域', key: 'database', render: row => row.database || (row.model === 'mq' ? '服务器实例' : '—') },
  { title: '状态', key: 'state', render: ({ state }) => h(NTag, { type: state.type, size: 'small' }, () => state.label) },
  {
    title: '最近完成时间', key: 'lastCompletedUnixSeconds',
    render: ({ lastCompletedUnixSeconds }) => lastCompletedUnixSeconds == null
      ? '—' : dateFormat.format(lastCompletedUnixSeconds * 1000),
  },
];

async function refresh(): Promise<void> {
  if (request || !auth.isSuperuser) return;
  const current = new AbortController();
  request = current;
  refreshing.value = true;
  try {
    const [liveResult, readyResult, probeResult] = await Promise.allSettled([
      auth.api.get('/healthz/live', { signal: current.signal, validateStatus: () => true }),
      loadReadiness(auth.api, current.signal),
      auth.api.get<ProbeSnapshot>('/v1/diagnostics/model-probes', { signal: current.signal }),
    ]);
    if (current.signal.aborted) return;
    live.value = liveResult.status === 'fulfilled' && liveResult.value.status === 200
      ? healthLabels.healthy : healthLabels.unreachable;
    ready.value = readyResult.status === 'fulfilled' ? healthLabels[readyResult.value.status] : healthLabels.unreachable;

    const body = probeResult.status === 'fulfilled' ? probeResult.value.data : null;
    if (body && typeof body.enabled === 'boolean' && Array.isArray(body.rows)) {
      snapshot.value = body;
      probeError.value = '';
    } else {
      snapshot.value = null;
      probeError.value = '无法读取服务端的探测快照。';
    }
  } finally {
    request = undefined;
    refreshing.value = false;
  }
}

onMounted(() => {
  void refresh();
  timer = setInterval(() => { if (!document.hidden) void refresh(); }, 30_000);
});

onBeforeUnmount(() => {
  if (timer) clearInterval(timer);
  request?.abort();
});
</script>

<style scoped>
.instance-observation { margin-block: 16px; }
.instance-health { display: flex; flex-wrap: wrap; gap: 8px 16px; margin-bottom: 12px; }
.instance-health > span { display: inline-flex; align-items: center; gap: 8px; }
</style>
