---
layout: default
title: "管理工具与三面能力矩阵"
description: "SonnetDB 九模型管理工作台、Web Admin / Studio 桌面 / VS Code 三面 parity、对标产品、权限边界和 e2e smoke 说明。"
permalink: /management-tools/
---

# 管理工具与三面能力矩阵

SonnetDB 的管理工具共用一套服务端契约和权限模型，但面向三种不同场景：

- **Web Admin** 是旗舰管理面的目标宿主，承载统一的多模型浏览、编辑、治理和监控工作台。当前公开候选仍按 M47 的限定 R1 范围验收。
- **Studio 桌面** 打包同一套 Web Admin，并增加本地文件对话框、磁盘连接库和托管本地 Server。
- **VS Code** 是 Remote-first 的开发者子集，重点是 schema / 多模型只读浏览、SQL、结果视图和 Copilot，不复制完整治理工作台。

本文的原始矩阵是 2026-09-01 的历史实现快照。表格中的 `完整` 只表示当时源码或 fixture 存在专用入口，不表示当前公开候选、真实 Server、三宿主、安装、容量或生产门禁已经通过。当前事实以 [M47 统一工作台路线](design/m47-unified-management-workbench.md)、[能力成熟度](capability-maturity.md) 和 [2026-12 全仓综合审计](audits/comprehensive-capability-audit-20261213.md) 为准。对标产品用于确定交互方向，不表示 wire protocol、集群能力或全部功能等价。原生属性图当前为 Graph Beta，不表示生产发布门禁已经通过。

当前候选的可见边界如下。M47 Preview 1 是限定 Windows R1 Web 范围，Studio 的干净安装和宿主旅程、VS Code 的完整 Extension Host 旅程，以及九模型专用写入、恢复、容量和固定硬件证据分别验收。路由可进入、fixture 可点击和组件可构建都只能证明 UI 入口存在，不能证明后端模型已经可生产使用。

| 证据标签 | 含义 |
| --- | --- |
| `source` | 源码中有入口或组件 |
| `fixture` | 测试夹具或设计评审路径可见 |
| `runtime` | 真实 Server 或宿主执行过 |
| `release` | 同提交公开包、安装物或镜像已核对 |
| `field` | 固定硬件、现场或长期运行已核对 |

Web Admin 的 SQL 工作区固定以上方工具栏和编辑器、下方结果区组织查询流程。执行反馈、表格、图表和轨迹分别进入下方的“提示 / 表格 / 图表 / 轨迹”页签；有列结果自动打开表格，错误、无结果和写入审批进入提示，不再弹出覆盖编辑器的结果抽屉。其他多模型工作台仍复用共享浮动结果面板。

## 九模型工作台

| 数据模型 | SonnetDB 工作台 | 重点能力 | 对标单品 | Web Admin | Studio 桌面 | VS Code |
| --- | --- | --- | --- | --- | --- | --- |
| 时序 measurement | Measurement Workbench + SQL + Trajectory | 点编辑、文件导入、目标监控、schema、图表、轨迹 | InfluxDB Explorer / Grafana Explore | partial，source/fixture | not_run，宿主验收待做 | partial，查询子集 |
| 关系表 | Relational Table Workbench | 数据网格、行编辑、EXPLAIN、设计器、索引、ER、导入导出 | pgAdmin / SSMS / Navicat / DBeaver | partial，source/fixture | not_run，宿主验收待做 | partial，查询子集 |
| 文档集合 | Document Collection Workbench | 查询构建器、CRUD、局部更新预览、索引设计、Change Feed、validator、JSONL | MongoDB Compass | partial，source/fixture | not_run，专用流程待验 | partial，查询子集 |
| KV keyspace | KV Keyspace Workbench | 前缀扫描、TTL、类型化值、批量操作 | RedisInsight | partial，source/fixture | not_run，专用流程待验 | partial，只读子集 |
| SonnetMQ | SonnetMQ Workbench | topic、消息、publish/ack、lag、吞吐、retention | Kafka UI / RabbitMQ Management / EMQX Dashboard | partial，source/fixture | not_run，实例恢复待验 | partial，只读子集 |
| 向量 | Vector Search Workbench | 索引参数、raw/embed query、Top-K、metadata filter | Milvus Attu / Qdrant Console | partial，source/fixture | not_run，质量和宿主待验 | partial，只读预览 |
| 全文 | FullText Search Workbench | BM25、评分高亮、analyzer、查询构建、rebuild | Kibana / OpenSearch Dashboards | partial，source/fixture | not_run，专用流程待验 | partial，只读预览 |
| 对象桶 | Object Bucket Workbench | 桶/对象、上传下载、版本、multipart、治理、审计 | MinIO Console / S3 Browser | partial，source/fixture | not_run，大文件和宿主待验 | partial，只读预览 |
| 原生属性图（Graph Beta） | Graph Workbench + SQL/PGQ | 有界画布、schema/索引、顶点/边 staged edit、导入导出、维护与审计 | Neo4j Browser / Memgraph Lab | beta，source/fixture | beta，宿主与生产门禁待验 | beta，SQL/PGQ 子集 |

![Web Admin SonnetMQ 工作台与统一多模型 Explorer]({{ site.docs_baseurl | default: '/help' }}/assets/management-workbench-mq.png)

图中页面由 #260 e2e fixture 驱动，展示统一 Explorer、MQ 消息浏览、消费者 lag、吞吐/积压、retention 和消息 inspector。fixture 只替代后端数据，截图中的路由、组件、布局和交互代码均为生产 Web Admin。

## Web Admin parity

下表保留历史设计与 fixture 覆盖范围，表示源码和测试路径曾经接线。它不表示当前 M47 候选已经通过真实 Server、权限、恢复、容量或生产验收。当前成熟度和证据层级以本文顶部标签和综合审计为准。

| 数据模型 | 浏览 | 查询 | 编辑 | 导入导出 | 监控 |
| --- | --- | --- | --- | --- | --- |
| 时序 | source/fixture：measurement/列/索引 | source/fixture：时间窗/TAG 过滤、SQL、图表、Trajectory | source/fixture：点新增/校正/删除，统一 preview | source/fixture：CSV/JSON/JSONL 导入导出 | source/fixture：单 Measurement 趋势与最近结果 |
| 关系 | source/fixture：表、列、主外键、索引 | source/fixture：分页/过滤/排序、SQL、EXPLAIN | source/fixture：行编辑、表设计、索引维护 | source/fixture：CSV/JSON/JSONL、DDL | source/fixture：单表最近结果与查询耗时 |
| 文档 | source/fixture：集合、索引、validator | source/fixture：filter、find/count/distinct/aggregate | source/fixture：CRUD、局部更新预览、索引设计 | source/fixture：JSON/JSONL 分批路径 | source/fixture：操作历史与 Change Feed Viewer |
| KV | source/fixture：keyspace、prefix、TTL、值视图 | source/fixture：scan/get-many | source/fixture：set/remove/expire/persist/prefix delete | source/fixture：Base64 值和 JSONL round-trip | source/fixture：key/expiry 统计局部路径 |
| SonnetMQ | source/fixture：topic、offset、header、payload | source/fixture：offset browse、时间定位 | source/fixture：publish/ack 预览 | source/fixture：JSON/JSONL/NDJSON 导入路径 | source/fixture：lag、吞吐、backlog、DLQ |
| 向量 | source/fixture：索引/维度/metric/HNSW 参数 | source/fixture：raw/embed Top-K、filter | source/fixture：Measurement 向量身份变更预览 | source/fixture：向量点导入局部路径 | source/fixture：row count 与索引统计 |
| 全文 | source/fixture：索引/doc/term/tokenizer | source/fixture：BM25、fuzzy/phrase/boolean、analyze | source/fixture：文档导入与 staged rebuild | source/fixture：JSON/JSONL/NDJSON 导入局部路径 | source/fixture：doc/term 统计 |
| 对象桶 | source/fixture：bucket/prefix/object/version/multipart | source/fixture：metadata、range preview、audit | source/fixture：上传、复制、删除、治理局部路径 | source/fixture：上传/下载 | source/fixture：容量、quota、版本和 audit |
| 原生属性图（Beta） | beta source/fixture：graph、label、属性索引和有界拓扑 | beta source/fixture：SQL/PGQ 和有界画布 | beta source/fixture：顶点/边 staged upsert/delete | beta source/fixture：受治理导入导出局部路径 | beta source/fixture：度分布和慢遍历局部路径 |

所有危险写、导入、删除和 rebuild 都必须经过 `WriteApprovalPanel`、dry-run 或明确确认之一。权限仍由当前 bearer token 和数据库 grant 决定，前端不绕过服务端鉴权。

## Studio 桌面 parity

Studio 桌面目标是复用 Web Admin 模型能力。实际模型级 parity、干净安装、WebView2、进程生命周期和本地 Server 旅程仍需逐项取证，不能由 Web Admin 的源码或 fixture 自动推导。桌面增量如下：

| 桌面能力 | 当前状态 | 实现边界 |
| --- | --- | --- |
| 原生打开/保存文件 | source/fixture | loopback bridge + 启动期随机 token；共享结果导出和关系导入导出已接线 |
| 磁盘连接库 | source/fixture | profile 落 `connections.json`；鉴权 token 不落盘 |
| 托管本地 Server | source/fixture | 指定 `data root` 启停进程并轮询 `/healthz`；可选择退出时保留 |
| 浏览器降级 | source/fixture | bridge 不可用时回退 `localStorage`、浏览器下载和 file input |
| 对象/备份专用原生文件接线 | source/fixture | 对象上传/下载与 Multipart 分片优先走二进制原生对话框；备份、恢复和 data root 使用原生目录选择器，浏览器环境自动降级 |
| 宿主原生菜单 | source/fixture | File / View / Local Server 动作已映射为 Win32 菜单，并通过 NativeWebHost JS bridge 复用工作台文件、结果、历史与 Server 流程 |

![Studio 桌面 bridge 状态与托管本地 Server 控件]({{ site.docs_baseurl | default: '/help' }}/assets/studio-native-bridge.png)

bridge 仅监听 `127.0.0.1`，请求必须携带当前 Studio 进程生成的 token。连接库不保存 bearer token；Web Admin 登录会话继续负责 API 凭据。

## VS Code parity

[从 Visual Studio Marketplace 安装 SonnetDB for VS Code](https://marketplace.visualstudio.com/items?itemName=iotsharp.sonnetdb-vscode)，或在终端运行：

```powershell
code --install-extension iotsharp.sonnetdb-vscode
```

| 数据模型 | 浏览 | 查询 | 编辑 | 导入导出 | 监控 |
| --- | --- | --- | --- | --- | --- |
| 时序 | source/fixture：measurement/列 | source/fixture：SQL + Table/Raw/Chart，GEO 可用 Trajectory | 不支持：不计入任意 SQL 写入能力 | 不支持 | 不支持 |
| 关系 | source/fixture：表/列 | source/fixture：SQL + Table/Raw/Chart | 不支持 | 不支持 | 不支持 |
| 文档 | source/fixture：集合/index metadata | 部分：专用只读 find 面板与 SQL | 不支持 | 不支持 | 不支持 |
| KV | source/fixture：keyspace/entry preview | source/fixture：只读 scan preview | 不支持 | 不支持 | 不支持 |
| SonnetMQ | source/fixture：topic/message preview | source/fixture：只读 browse | 不支持 | 不支持 | source/fixture：运行监控快照展示 lag、retention 与 DLQ 状态 |
| 向量 | source/fixture：index metadata | source/fixture：search-preview/embed-preview | 不支持 | 不支持 | 不支持 |
| 全文 | source/fixture：index metadata | source/fixture：search-preview/analyze | 不支持 | 不支持 | 不支持 |
| 对象桶 | source/fixture：bucket/object metadata | source/fixture：prefix 只读 list | 不支持 | 不支持 | 不支持 |
| 原生属性图（Beta） | 不支持专用 Graph Explorer | 部分：通用 SQL/PGQ `GRAPH_TABLE` | 不支持 | 不支持 | 不支持 |

VS Code 的 Query Result Webview 提供 Table / Raw / Chart，并在结果包含 GEOPOINT / GeoJSON Point 时增加 Trajectory 视图；轨迹会按时间列排序，并可按低基数设备或 TAG 列自动分组。连接 profile 存在 `globalState`，token 存在 `SecretStorage`。Copilot 默认 `read-only`；切换 `read-write` 会先显示 VS Code modal 确认，但这不等于提供完整 per-model 编辑工作台。

## 三面共享边界

| 能力 | Web Admin | Studio 桌面 | VS Code |
| --- | --- | --- | --- |
| 服务端契约 | `/v1/db`、schema、SQL、#245 多模型管理契约 | 与 Web Admin 相同 | 同一批 HTTP 契约的开发者子集 |
| 连接持久化 | 浏览器 `localStorage` | 磁盘 `connections.json` | VS Code `globalState` |
| token 存储 | 当前登录会话 | 当前登录会话，不进连接库 | `SecretStorage` |
| 结果面板 | Table / Raw / JSON / Chart，GEO 可用 Map | 与 Web Admin 相同，保存可走原生对话框 | Table / Raw / Chart，GEO 可用 Trajectory |
| 写审批 | 跨模型 staged preview / dry-run / confirm | 与 Web Admin 相同 | 无完整模型写工作台；Copilot read-write 仅做前置确认 |
| Copilot | 全局 CopilotDock | 与 Web Admin 相同 | 独立 streaming webview |

## 自动化与发布门禁

Web Admin 使用 Playwright 在真实 Chromium 中加载生产 Vue 页面。以下是 2026-09 历史套件的 43 条 e2e 及统一 fixture 覆盖范围。它们证明当时的源码和夹具路径存在，当前提交的完整套件、真实 Server 和宿主门禁仍需按 M47 重新读回：

- SQL、时序 Measurement、关系、文档、KV、MQ、向量、全文、对象桶和原生属性图工作台均可由路由进入。
- Document 工作台覆盖可视化查询、更新前后预览、索引设计与校验、Change Feed 暂停/续传和前后镜像；所有写操作继续进入共享审批。
- Measurement 文件导入会完成列映射与类型校验，点写入/校正/删除统一进入共享审批；校正点必须改变 time 或 TAG 身份，避免持久 tombstone 屏蔽同身份重写；目标监控可在单 Measurement 与单关系表间切换。
- 统一 Explorer 同时出现 Measurements、Tables、Collections、KV、Vector、FullText、MQ、Buckets 和 Graphs。
- Studio bridge 能加载磁盘连接 profile，并展示本地 Server 的 Health / Stop 状态。
- 截图与 smoke 共用 fixture，避免文档示例和实际契约分叉。

```powershell
cd web
npm run test:e2e
npm run docs:screenshots
```

首次配置 Playwright 的开发机或 CI runner 需要准备 Chromium；已预装浏览器的开发机不应在日常回归中重复下载。

Server 使用真实 Kestrel、临时数据库目录和 admin / readonly token 执行 8 条契约端到端测试，覆盖 KV、向量、全文、MQ、游标分页、输入拒绝和未认证访问。指定独立 artifacts 目录可避免本机已运行的 SonnetDB 锁住默认构建输出：

```powershell
dotnet test tests/SonnetDB.Tests/SonnetDB.Tests.csproj `
  --configuration Release `
  --artifacts-path artifacts/m29-server `
  --filter FullyQualifiedName~ManagementContractEndpointTests
```

Studio 桌面宿主在 Windows Release 配置下单独编译，确保 NativeWebHost bridge、source-generated JSON 和现有 Win32 原生菜单基础映射持续可构建：

```powershell
dotnet build src/SonnetDB.Studio/SonnetDB.Studio.csproj `
  --configuration Release `
  --artifacts-path artifacts/m29-studio
```

VS Code 扩展使用 loopback HTTP server 对 `SonnetDbClient` 做消费端 smoke，覆盖 schema、SQL NDJSON、KV、向量、全文、MQ 监控和对象桶；另用真实 VS Code 验证 Extension Host：

```powershell
cd extensions/sonnetdb-vscode
npm test
npm run test:host
```

当前 CI 会生成开发验证用 VSIX artifact，并在 Windows 隔离 user-data/extension 目录中运行真实 VS Code Extension Host smoke，覆盖扩展激活、命令、diagnostics、signature help 与 quick fix。Marketplace 安装入口已经公开；后续版本更新继续执行完整测试、隔离安装、明确授权和远端哈希核对。

`.github/workflows/management-workbench-smoke.yml` 会在管理面、共享契约或桌面宿主相关路径变化时运行 8 条 Server 契约 e2e、Web production build、43 条 Chromium e2e、Windows Studio Release build、12 条 VS Code consumer / language-helper smoke、真实 Extension Host smoke，并生成开发验证用 VSIX。Server TRX 与 Web 失败 trace 会上传为 workflow artifact。

## #258 / #259 核查结论

| 范围 | 已实现证据 | 收口结论 |
| --- | --- | --- |
| #258 bridge 鉴权与 manifest | `StudioBridgeHost.cs`、`StudioBridgeContracts.cs`、`StudioDesktopApp.cs` | 已实现 loopback + capability manifest 和状态 API；请求仅接受配置的 Studio origin 与 header token，启动配置通过 NativeWebHost 内存握手注入，URL/query/browser storage 不再承载凭据 |
| #258 文件与连接库 | `StudioFileDialogService.cs`、`StudioConnectionLibrary.cs`、`studioNativeBridge.ts` | 文本/二进制打开保存、目录选择、关系与对象导入导出、备份/恢复目录和磁盘连接库均已接线 |
| #258 托管本地 Server | `StudioManagedServerHost.cs`、`Program.cs` | 已实现进程启停、data root、健康检查与退出策略 |
| #258 原生菜单 | `StudioDesktopActions.cs`、`StudioNativeMenu.cs` | manifest 与 Win32 菜单共用动作目录；窗口命令经 NativeWebHost JS bridge 回到共享工作台流程 |
| #259 多模型消费 | `sonnetdbClient.ts`、`sonnetdbTreeDataProvider.ts`、`extension.ts` | KV/向量/全文/MQ 只读浏览与预览已接线；`0.3.0` 继续补齐对象桶与实例/MQ 监控快照 |
| #259 结果与 Copilot | `queryResultPanel.ts`、`copilotPanel.ts` | Table/Raw/Chart、GEOPOINT Trajectory 与 streaming Copilot 已实现；完整编辑仍不属于 VS Code 定位 |

这两个范围没有引入新的存储、查询或写入语义；三面继续以授权 HTTP 契约为边界。
