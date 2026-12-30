# SonnetDB 原生 RAG 体系与实施合同

状态为路线图设计，本文不代表功能已经实现。

本文定义 SonnetDB 后续 RAG 的统一技术路线。RAGFlow、MinerU 和其它开源项目只作为机制参考，SonnetDB 不引入它们的运行时、专用中间格式或整套服务栈。所有交付都必须遵守 SonnetDB 的 generation、权限、资源预算、恢复、NativeAOT、零 Core 第三方运行时依赖和单节点产品边界。

## 1. 目标和边界

SonnetDB 原生 RAG 的目标是把原始文档、结构、检索表示、知识编译结果和证据回答纳入同一套可恢复、可审计、可重建的数据合同。

本体系需要解决以下实际问题。

- 复杂 PDF、Office、表格、图纸文字和工程手册的结构保持
- 细粒度召回和完整上下文之间的平衡
- 表格检索的向量数量、输入 token 和引用精度
- 关键词、编号、型号、参数和自然语言问题的混合检索
- 同一文档的解析、向量、检索投影和知识工件增量复用
- 生成摘要、事实和关系时的来源约束
- 多轮检索的终止、预算、权限和证据充分性
- 删除、版本切换、generation 回滚和缓存失效
- 真实业务语料下的召回、引用、成本和延迟验收

以下内容不属于本体系的默认目标。

- 引入 RAGFlow 的运行时或服务依赖
- 在 Core 中依赖 Python、Go、ONNX Runtime、Elasticsearch 或 Docker
- 把模型生成的摘要、标签或关系当作原始事实
- 把 PageIndex、GraphRAG、RAPTOR 或 TreeRAG 设为唯一检索入口
- 默认开放无限多轮 Agent、外部工具调用或业务写入
- 把局部 fixture、词频向量或单次本地结果写成真实模型质量
- 把 CAD 转 PDF 作为 CAD 原生支持

## 2. 统一架构

```text
源对象
  ↓
RagDocumentTextSnapshot
  ↓
结构化内容节点
  ├── 文档、页、章节、段落
  ├── 表格、行、单元格
  ├── 图片、图纸文字和只读几何引用
  └── 统一来源位置
  ↓
检索投影
  ├── 全文投影
  ├── 向量投影
  ├── 关键词投影
  ├── 自动问题投影
  ├── 元数据投影
  ├── 摘要投影
  └── ClaimEvidence 投影
  ↓
不可变 generation 发布
  ↓
有界 RagSearchPlan
  ├── 权限和元数据过滤
  ├── 全文召回
  ├── 向量召回
  ├── 表格行召回
  ├── 结构导航
  ├── 可选重排
  └── 父上下文扩展
  ↓
证据充分性判断
  ├── 返回原始证据
  ├── 有界继续检索
  └── 明确拒答
  ↓
带 EvidenceSpan 的回答上下文
```

原始证据是事实来源。检索投影和知识编译结果都是可失效、可删除、可重建的派生数据。模型只能生成候选内容，不能扩大授权集合，不能修改来源身份，也不能自行生成未经存储验证的引用 ID。

## 3. 数据和接口合同

### 3.1 结构化内容节点

现有 `RagDocumentTextSnapshot`、`SemanticContentChunk`、`SemanticContentSourceLocation` 和 `ParentSectionNumber` 继续作为基础。后续增加结构节点时，必须保持以下字段语义。

| 字段 | 要求 |
|---|---|
| `databaseId` | 记录数据库边界，禁止跨库复用节点身份 |
| `stream` | 记录 RAG stream |
| `generationId` | 绑定发布版本 |
| `documentId` | 原始内容稳定身份 |
| `contentId` | 父内容稳定身份 |
| `nodeId` | 文档结构节点身份 |
| `parentNodeId` | 可选父节点身份 |
| `nodeKind` | 文档、页、章节、段落、表格、行、单元格、图片或图纸节点 |
| `sourceHash` | 原始对象或解析快照摘要 |
| `parserId` | 解析器身份 |
| `parserVersion` | 解析器版本 |
| `sourceLocation` | 页、段落、表格、行、列或实体位置 |
| `textOffset` | 统一正文偏移，未知时明确为空 |
| `accessScope` | 权限范围或继承来源 |

节点 ID 必须稳定、可验证并带有数据库、stream、generation 或 sourceHash 的必要边界。不得只用正文哈希或文档内序号作为跨数据集身份。

### 3.2 检索投影

检索投影用于把同一个原始节点表示成不同的检索输入。每个投影都必须回指原始节点，并且独立记录版本和模型信息。

```text
RagRetrievalProjection
├── projectionId
├── projectionType
├── projectionVersion
├── sourceNodeId
├── sourceHash
├── generationId
├── profileId
├── modelId
├── modelRevision
├── text
├── metadata
├── sourceLocations
└── diagnostics
```

第一阶段优先生成无需模型的投影。

- 标题路径
- 章节编号
- 表头
- 设备型号
- 故障码
- 料号
- 参数名
- 数值和单位
- 文件名和文档类型
- 版本和日期

模型生成的关键词、自动问题、摘要、标签和实体关系必须是显式可选项。模型不可用、模型调用失败或投影版本变化时，原始全文和向量检索继续可用。

### 3.3 检索计划

`RagGenerationSearch` 继续提供确定性的基础召回和融合。后续在其上增加 `RagSearchPlan`，将检索行为完整记录并传递到 Server、CLI、SDK 和 MCP。

```text
RagSearchPlan
├── queryMode
├── vectorWeight
├── keywordWeight
├── similarityThreshold
├── topK
├── candidateLimit
├── metadataFilter
├── allowedDocumentIds
├── rerankProfile
├── parentContextBudget
├── compiledArtifactPolicy
├── maxRounds
├── maxModelCalls
├── maxPromptTokens
├── maxDuration
└── dataEgressPolicy
```

第一阶段使用规则分类确定查询模式。

- 型号、故障码、料号和条款编号提高全文和精确匹配权重
- 参数名和数值进入表格行检索
- 如何处理、检修步骤和原因类问题使用向量检索及父上下文
- 比较问题同时使用多个文档或多个实体过滤
- 日期和版本问题优先使用元数据过滤
- 多跳问题允许进入有界 SearchRound

模型查询改写只能产生候选查询，必须在同一授权集合、同一 generation 和同一总预算内执行。

### 3.4 EvidenceSpan 和 ClaimEvidence

证据回答需要从分块引用提升到文本范围引用。

```text
RagEvidenceSpan
├── evidenceId
├── sourceNodeId
├── chunkId
├── sourceHash
├── generationId
├── startOffset
├── endOffset
├── sourceLocation
├── quotedTextHash
└── accessScope
```

```text
RagClaimEvidence
├── claimId
├── claimText
├── evidenceSpans
├── extractorVersion
├── modelProfile
├── confidence
├── status
└── diagnostics
```

任何需要写入回答、摘要、参数解释或结构化结果的事实，都应当能回指一个或多个 `RagEvidenceSpan`。无法回指的内容只能作为未验证候选，不能进入有出处的回答。

### 3.5 知识编译工件

知识编译结果统一使用 `RagCompiledArtifact` 表示。具体的树、PageIndex、Wiki、Graph、Timeline 和 Mind Map 都属于工件类型。

```text
RagCompiledArtifact
├── artifactId
├── artifactType
├── artifactVersion
├── scope
├── sourceGenerationIds
├── sourceDocumentIds
├── sourceNodeIds
├── sourceHashes
├── compilerVersion
├── modelProfile
├── payload
├── diagnostics
├── accessScope
└── status
```

第一阶段只实现确定性文档导航树。摘要、事实、关系和数据集级工件必须在导航树稳定后逐项增加。

### 3.6 有界多轮检索

多轮检索使用有限状态机，不使用无限 Agent 循环。

```text
Received
  ↓
Classified
  ↓
Retrieved
  ↓
Expanded
  ↓
EvidenceChecked
  ├── Sufficient → Completed
  ├── Insufficient and budget remains → NextRound
  └── Insufficient and budget exhausted → Refused
```

每个 `RagSearchRound` 必须记录以下信息。

- round number
- parent query
- generated subqueries
- search plan
- candidate IDs
- rejected candidates and reasons
- evidence spans
- model calls
- token and time budget
- generation identity
- final decision

Agent 层不能直接执行数据库写入。外部工具调用和业务写回继续由更高层应用按现有审批合同处理。

## 4. 实施路线

### M44-A11 表格行检索与精确引用

状态为计划，优先级为 P0。

实际实现内容如下。

- 以行作为主要向量单元
- 把表格标题、章节路径、表头、首列身份和行值组合为行向量文本
- 单元格保留页、表、行、列引用，不默认单独生成向量
- 命中行后再执行单元格精确匹配
- 支持整页、单元格和行级三条路径对照
- 统计向量数、输入字符、真实 token、延迟和费用
- 保留表头继承和设备身份，禁止相似设备参数混引

退出条件如下。

- 固定参数表样本行级路径 Recall@K 不低于当前最佳基线
- 目标数值的单元格引用全部可回读
- 混引率不高于当前基线
- 真实 provider token 和费用有回执
- 旧整页路径保持兼容

### M44-A12 复杂版面阅读顺序和结构节点

状态为计划，优先级为 P0。

实际实现内容如下。

- PDF 多栏检测和有界栏顺序
- 页眉页脚、目录、脚注、尾注和浮动对象分类
- DOCX、PPTX、ODT 和 OfficeIMO 部件定位
- 跨页表格的重复表头识别
- 文本框和图形附近文字的来源保持
- 版面证据不足时回退原始顺序
- 输出回退诊断和受影响节点
- 让解析快照直接产出结构节点，而不是只产出拼接正文

退出条件如下。

- 固定多栏和复杂版面样本的段落顺序可回读
- 每个重排段落仍能定位页码或源部件
- 失败样本不被静默重排
- 取消、超时、损坏文档和预算超限有独立测试
- `layout` 版本变化能触发缓存和向量失效

### M44-A13 真实工程语料质量和成本评测

状态为计划，优先级为 P0。

实际实现内容如下。

- 建立授权手册、参数表、检修规程、设计说明和图纸文字集合
- 每个问题固定目标文档、目标块、目标引用和允许的答案范围
- 同时测试全文、向量、混合、行级表格、父上下文和重排
- 记录 Recall@K、nDCG、引用准确率、引用覆盖率、混引率和无证据拒答
- 记录向量数、真实 token、耗时、峰值内存、缓存命中和费用
- 区分 fixture、真实 provider、真实语料、生产服务和现场验收

退出条件如下。

- 评测集合有版本、哈希、授权范围和标注回读
- 真实模型结果和账单不再用 fixture 代替
- 每次质量报告可以按 commit、profile、模型和硬件复算
- 失败案例可定位到解析、切块、召回、重排、上下文或回答阶段

### M44-A14 设计图和 CAD 只读摄取

状态为计划，优先级为 P1。

实际实现内容如下。

- 先完善 Visio 的页面、形状、连接线、文字和标题栏来源
- 分别评估 DWG、DXF 和 DGN 的解析库、许可证、NativeAOT 和跨平台边界
- 识别图幅、比例、单位、图层、布局、视口、块引用、文字、标注、表格、标题栏和坐标范围
- 每条引用保留文件、布局、图层、实体类型、稳定实体身份和可选几何包围盒
- 图纸预览、OCR、原生文字和几何实体分成不同证据层
- 默认不执行脚本、不加载外部引用、不访问网络路径、不写回原图

退出条件如下。

- 至少一组授权真实样本可以稳定解析并回读实体身份
- 恶意文件、外部引用、超大图形和异常坐标有预算保护
- 许可证、NativeAOT 和跨平台结果写入评测报告
- 不把 PDF 转换结果写成 CAD 原生能力

### M44-A15 文档与资产质量门禁

状态为计划，优先级为 P1。

实际实现内容如下。

- 统一解析、检索、引用、权限、删除、重开、恢复和缓存质量报告
- 记录 parser、profile、model、projection、compiler 和 generation 版本
- 记录正文哈希、派生工件哈希和证据范围哈希
- 记录失败、回退、未知和未执行状态
- 将真实 provider、NativeAOT、许可证、容量和生产限制单独登记

退出条件如下。

- 质量报告能区分源码、fixture、真实服务、发布物和现场结果
- 权限泄露目标为零
- 删除和版本更新不能留下可检索的旧证据
- 数据库重开、generation 回滚和缓存损坏有回归证据

### M44-A16 结构化内容层和原生 RAG 内容图

状态为计划，优先级为 P0。

实际实现内容如下。

- 在现有文档快照和来源位置之上增加文档结构节点
- 统一表示页、章节、段落、表格、行、单元格、图片和图纸实体
- 让父上下文、表格行检索和知识编译共用同一节点身份
- 保留节点的 generation、sourceHash、权限和解析版本
- 旧快照缺少结构信息时回退现有检索，不猜测节点关系

退出条件如下。

- 节点身份稳定且跨 generation 可核对
- 同一来源可以同时生成全文、向量、表格和证据投影
- 删除、更新、重解析和缓存回退不产生悬空节点

### M44-A17 检索投影和 SearchPlan

状态为计划，优先级为 P0。

实际实现内容如下。

- 增加规则型标题、编号、型号、参数、单位和元数据投影
- 增加可选关键词、自动问题和摘要投影
- 增加元数据过滤、阈值、权重、候选窗口和重排配置
- 将所有检索行为记录成可复算的 `RagSearchPlan`
- 模型投影失败时保留原始路径
- 缓存键绑定 sourceHash、parser、chunking、profile、model 和 projection version

退出条件如下。

- 不同投影都能回指同一原始节点
- 过滤在召回和模型输入构造之前生效
- 投影版本或模型版本变化会失效并可重建
- Server、CLI、SDK 和 MCP 使用同一计划合同

### M44-A18 EvidenceSpan 和 ClaimEvidence

状态为计划，优先级为 P0。

实际实现内容如下。

- 在 chunk 引用之上增加文本偏移级证据
- 让参数、步骤、事实和摘要回指原文范围
- 保留 quote hash、sourceHash、generation 和权限
- 对矛盾事实保留多个来源和冲突状态
- 无证据内容不能进入有出处回答

退出条件如下。

- 目标回答中的事实能够逐条回读原文
- 文本更新后旧 EvidenceSpan 失效
- 删除或权限变化后引用立即不可用
- 模型生成引用 ID 不被直接信任

### M44-A19 知识编译工件

状态为计划，优先级为 P1。

实际实现内容如下。

- 先实现确定性文档导航树
- 再实现可选章节摘要和 PageIndex 类导航信息
- 再实现带 EvidenceSpan 的原子事实
- 最后评估跨文档术语表、时间线、设备关系和 Wiki
- 所有工件都绑定输入 generation、sourceHash 和编译版本
- 原始全文和混合检索保持独立可用

退出条件如下。

- 工件可增量编译、回滚、删除和重建
- 工件不能提供无来源事实
- 真实多文档任务证明工件有收益时才扩大范围
- 工件质量低于原始检索时自动回退

### M44-A20 有界 Agentic Retrieval

状态为计划，优先级为 P1。

实际实现内容如下。

- 增加查询分类、子查询、证据合并和充分性判断
- 使用有限 `RagSearchRound` 状态机
- 设置最大轮次、模型调用数、prompt token、候选数和总时限
- 只在授权集合和同一 generation 中继续检索
- 证据不足时继续有限检索或明确拒答
- 首版禁止数据库写入和无限外部工具调用

退出条件如下。

- 简单问题不会无谓增加模型调用
- 多轮问题的每一轮都可回读候选和证据
- 预算、取消、超时、模型失败和重试均有明确终态
- 无证据问题不会生成看似有出处的答案

### M44-A21 派生缓存和可恢复编译任务

状态为计划，优先级为 P1。

实际实现内容如下。

- 在解析快照缓存和向量复用之上增加投影和工件缓存
- 缓存键包含源版本、解析版本、分块参数、profile、model 和投影版本
- 只在成功发布后写入成功缓存状态
- 保留失败诊断，允许有界重试
- 数据集级编译支持增量输入，不进行无界全量重扫
- 缓存和任务绑定数据库、stream、generation 和权限范围

退出条件如下。

- 重开、取消、强杀、损坏缓存和失败 provider 均可恢复
- 新 generation 不被旧任务覆盖
- 同一成功结果不会重复产生模型调用
- 缓存故障不会破坏已经发布的 generation

### M44-A22 API、SDK、CLI 和 MCP 统一入口

状态为计划，优先级为 P1。

实际实现内容如下。

- Core 提供确定性检索和证据合同
- Server 提供对象摄取、检索计划、投影和编译任务管理
- CLI 提供离线解析、投影、编译和评测报告
- SDK 提供强类型 SearchPlan、EvidenceSpan 和编译工件访问
- MCP 暴露只读检索、证据和质量报告工具
- 所有入口共享 profile、权限、generation 和预算校验

退出条件如下。

- 同一 generation 在嵌入式、Server、CLI、SDK 和 MCP 的读取结果一致
- JSON 使用 source-generated context
- NativeAOT 和 trim 分析无新增警告
- 审计不保存未批准的正文或密钥

## 5. 缓存和发布语义

所有 RAG 派生数据都必须服从以下顺序。

```text
固定源版本
  ↓
解析快照
  ↓
结构节点和检索投影
  ↓
模型向量或编译工件
  ↓
完整校验
  ↓
generation 原子发布
  ↓
成功缓存发布
```

任何解析、投影、模型、编译或权限错误都不能发布部分 generation。已发布 generation 不因新任务失败而改变。旧缓存只能在 sourceHash、objectVersion、parserVersion、profile、model 和 accessScope 全部匹配时复用。

## 6. 质量门禁

每一项实现都必须同时登记质量、成本、资源和安全证据。

| 维度 | 最低要求 |
|---|---|
| 召回 | Recall@K、nDCG、MRR 或适用的结构化指标 |
| 引用 | 引用精度、引用覆盖率、EvidenceSpan 回读 |
| 拒答 | 无证据拒答和矛盾事实处理 |
| 混引 | 相似设备、相似故障码和跨文档混引率 |
| 成本 | 向量数量、真实 token、模型调用数和费用 |
| 延迟 | P50、P95、P99、取消和超时 |
| 缓存 | 解析、向量、投影和工件命中率 |
| 权限 | 召回前过滤、prompt 过滤和删除同步 |
| 恢复 | 重开、generation 回滚、强杀、缓存损坏和失败重试 |
| 发行 | Restore、Release build、format、NativeAOT、许可证和依赖摘要 |

fixture 结果只能作为合同测试。真实模型质量、真实 provider 账单、目标硬件容量、生产服务和现场验收分别记录，不能互相替代。

## 7. 建议执行顺序

1. 完成 M44-A11、M44-A12 和 M44-A13，先解决表格成本、复杂版面和真实评测。
2. 完成 M44-A16、M44-A17 和 M44-A18，建立统一结构、投影、检索计划和证据范围。
3. 完成 M44-A21，扩展解析缓存、移动段落复用和有界编译任务。
4. 完成 M44-A19，先做确定性导航树，再选择摘要、事实和跨文档工件。
5. 完成 M44-A20，增加有界多轮检索和无证据拒答。
6. 完成 M44-A22，将合同接入 Server、CLI、SDK 和 MCP。
7. 按 M44-A14 和 M44-A15 验收设计图、CAD、许可证、NativeAOT、权限、恢复和生产边界。

每个实现 PR 只关闭一个可审查切片。路线图状态只有在代码、适用测试和证据门禁完成后才能从 planned 变更为 implemented 或 verified。
