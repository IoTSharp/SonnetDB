# SonnetDB 协作约定

## 1. 先确认范围与归属

- 遵守当前请求、机器和所在目录的适用指令。冲突时遵循更高优先级并在交接中说明。机器级 PowerShell、SSH、代理、有界执行、资源回收和 Graphify 禁令持续有效。
- 开始先读 [HANDOFF.md](HANDOFF.md) 最新记录，按任务关键词定位相关历史段落和证据。缺失则在修改前创建并记录缺口。用 `git status --short --branch` 和 `git rev-parse --short HEAD` 核对分支、基线、暂存和未跟踪文件。
- 对照现有实现、测试、专题合同和真实入口明确用户、主流程、输入输出、失败边界与可检查结果。确认涉及的 API、格式、权限、恢复和部署影响，列出本次拥有的文件、依赖、验证命令和完成范围。共享文档由主智能体串行维护。
- 只有未决问题会实质改变产品行为、兼容性或外部状态时，才就该问题询问并等待答案。低风险细节自行处理。遇阻可换等价方法，先完成独立部分，保留原失败证据，不擅自替换交付目标。
- 保留其他工作的文件、字节、暂存状态与归属。禁止 `reset --hard`、`clean`、全量 stash、宽泛 git add 或覆盖式复制。删除、移动、覆盖前核对绝对路径和归属，只清理本任务创建且不再需要的对象。仅修复已证实原因，范围外问题单列，不顺手重构或重复已完成功能。
- 本文件不授权提交、推送、发布、部署、重启、生产配置变更、数据库迁移、对外消息或其他外部写入。仅执行用户明确授权的动作。独立分支 `parity-results` 只保存 parity 结果，始终保留本地及远端引用，禁止合入开发分支。

## 2. 验证和外部操作

- 按本轮证据区分 `PASS`（执行达标且有收据）、`FAIL`（已执行未达标）、`UNKNOWN`（中断、结果不全或无法确认）、`NOT_RUN`（本轮未执行）、`BLOCKED`（明确外部前提阻塞）。记录超时、取消和重试的真实结果。分别说明源码、静态检查、构建、单元测试、真实服务、发布物、安装、固定硬件、现场、人验收及公开读回，性能、恢复、AOT 和长稳分别判定。
- 改代码或用户流程时先查已有测试，补最小回归集，覆盖正常、无效、缺失、空、单项、批量、极值、失败、取消、超时、重试、恢复和现有用户路径。界面还检查键盘、焦点、标签、错误、对比度、窄屏和操作反馈。可自动化的自动化，真实浏览器、设备和人工环节据实标记。
- 发布准备核对适用的 restore/build/format/test、配置和环境变量、迁移兼容、监控报错及回滚。每次外部创建、上传、POST、发布、关闭或删除前重读目标并去重，一次明确写入只请求一次，再独立读回目标侧和公开状态。结果未知先对账，禁止盲目重试。

## 3. SonnetDB 产品边界

SonnetDB 是使用 C# / .NET 10 实现的单节点多模型数据引擎。九种原生数据模型分别是时序、关系表、KV、JSON 文档、全文、向量、对象、SonnetMQ 和原生属性图；空间/轨迹、流处理/订阅、CDC/本地同步、AI/RAG、治理/恢复/观测是跨模型平台能力。数据库目录是持久化边界，Server 级身份、授权和 .system/mq 等实例资源有各自范围。

稳定产品描述必须遵守这些边界：

- 单节点不等于内置集群、分片、高可用或自动故障转移；
- SQL、对象、MongoDB-like、Redis-like、MQ、GQL 等入口提供的是 SonnetDB 的已声明子集，不自动构成外部协议或官方驱动兼容；
- Graph 是有限合同的 Beta 能力；存在实现入口不等于完成容量、固定硬件、长稳或生产门禁；
- 数据库备份和 Server 实例/MQ、CDC、RAG、外部对象等恢复范围必须分别说明；
- 源码实现、公开包、真实消费者、NativeAOT、安装、现场和生产证据是不同事实层；
- 当前能力和剩余工作以 [ROADMAP.md](ROADMAP.md)、能力证据索引和专题合同为准，不能把计划 ID、历史测试或旧发布说明写成已交付能力。

## 4. 工程与兼容性合同

### 4.1 存储布局和内存

- 自有源码默认禁止 `unsafe`。例外须独立 PR/ADR 说明原因、范围、替代方案和兼容风险并获评审批准。优先 `Span<T>`、`ReadOnlySpan<T>`、`Memory<T>`、`MemoryMarshal`、`BinaryPrimitives`、`ArrayPool<T>`、`stackalloc`、`[InlineArray(N)]`、`CollectionsMarshal`。
- FileHeader、SegmentHeader、BlockHeader 等固定结构必须是无托管引用的 unmanaged struct，使用 `[StructLayout(LayoutKind.Sequential, Pack = 1)]`，多字节字段统一 little-endian。改已发布布局时同步升级格式版本，迁移或明确拒绝旧格式，在 CHANGELOG 和 PR 说明兼容影响，增加 round-trip、旧版本及恢复边界测试。

### 4.2 C#、编译与依赖

- 构建 SDK 按 [global.json](global.json) 选择，目标框架与编译规则查 [Directory.Build.props](Directory.Build.props) 及具体项目。保持 Nullable、ImplicitUsings 为 enable，TreatWarningsAsErrors 为 true。禁止用 `#pragma warning disable`、降低严重级别或删除断言掩盖项目问题。核心库保持最小运行时依赖。新增依赖说明用途、许可证、AOT/trim 状态和不可用行为并通过评审。
- 类型、方法、属性用 PascalCase，私有字段用 _camelCase，局部变量和参数用 camelCase，接口用 IXxx，常量用 PascalCase。所有 public API（含构造函数）提供中文 XML 文档。使用 `ArgumentNullException.ThrowIfNull`、`ArgumentOutOfRangeException.ThrowIfNegative` 等现代校验。不吞掉 IOException、InvalidDataException 等存储异常。自定义异常放在 SonnetDB.Exceptions 并继承 Exception。

### 4.3 JSON、Trim 和 NativeAOT

- 生产 `System.Text.Json` 使用 source-generated context、`JsonTypeInfo<T>` 或手写 AOT 友好读写。DTO 改动同步登记 JsonSerializerContext。禁止依赖反射或动态代码的 `Serialize(value, options)`、`Deserialize<T>(json, options)` 等重载。第三方类型无法生成时用显式转换或隔离在明确的非 AOT 边界。
- Server、CLI、Native connector、Frame/REST 客户端和发布工具链的 JSON 变更，须在 AOT 分析或 NativeAOT 发布路径保持 0 个 IL/AOT 警告。禁止压制 IL2026、IL3050 等。分析结论限所查程序集和宿主，发布、运行、消费者、安装和现场须另验。

### 4.4 SQL 标识符大小写合同

表、measurement、视图、物化视图、关系列和 measurement 的 TAG/FIELD 保留创建时拼写。未加双引号的名称按 `OrdinalIgnoreCase` 解析；双引号名称按 `Ordinal` 精确解析；双引号内的 `""` 表示一个双引号。

表、measurement、视图和物化视图共享 SQL 数据源命名空间，同一命名空间禁止仅大小写不同的新增或重命名。旧目录若已存在冲突，普通引用必须报歧义，迁移工具只能显式检查和处理，不能静默选取、合并或覆盖。跨模型精确同名且引号无法消歧时，必须通过指明对象类型的 DDL 显式迁移。解析器必须把引号信息交给统一绑定阶段，执行器使用绑定后的原名；限定符、别名、CTE、DDL/DML 以及 Point/Line Protocol 摄取入口都遵守同一合同。该规则不改变字符串值、JSON 属性键或其他模型的数据键语义。

## 5. 文档和内容归属

- README 只放稳定产品入口、边界和导航。变更前查专题页和现有入口。路线、候选包、验证矩阵、发布状态和历史修正写入 ROADMAP、CHANGELOG、release/audit 或专题文档。保持 docs 首页和 AI 上下文的各自职责。区分源码、mock/fixture、真实服务、公开包、现场和生产证据。
- 仅内容任务使用私有 `IoTSharp/Publishing` 的 `D:/source/IoTSharp.Publishing/projects/sonnetdb/`。本仓 `.publishing/` 是指向同一实体且由 Git 和 Docker 忽略的兼容联接，不能重建第二份台账。事实回查产品源码，脚本来源查发布项目配置。正文、图片、人物、提示词及共用素材归 `blogs/`，渠道资料、JSON/JSONL 台账、审核与回执归 `channels/<channel>/`，新闻归 `press-releases/` 或 `releases/`。禁止写回产品源码或 docs。docs 只保留产品、使用、开发、运维、发行、审计文档和必需图片。
- 发布临时脚本、预览、截图、调试仅放 `.publishing/tmp/<task>/`，结束清理自有临时资料。长期仅留定稿、配图、来源/哈希、发布 ID、去重台账及必要失败回执。迁移保留原身份及未知结果，禁止覆盖活跃台账、改写冻结素材刷新哈希。登录档案和凭据沿用原生命周期。逐篇进度、浏览器记录、渠道交接写对应渠道 PROGRESS.md 或 HANDOFF.md，根交接只留工程变化、目录约定和本地入口。
- 跨项目插图、封面和人物规范查 `D:/source/IoTSharp.Publishing/shared/editorial/standard/README.md`。本仓经兼容联接读取资料。讲解人物、文章封面或视频人物生成前读 `.publishing/blogs/character-profile.md` 和 `.publishing/blogs/assets/character/manifest.json`，实际用指定参考图和模型，保留输入输出 SHA、提示词和目视结果。缺档先恢复原件，禁止重建或编造批准记录。

## 6. 测试和提交门禁

- 单元测试覆盖率目标 80% 以上，门禁依 CI 和任务合同。保持 AsBytes/MemoryMarshal.Read 往返、空输入、单点、极值、WAL replay、Catalog 重载、Segment 读取、目录重开、MemTable 或对应模型的并发读写、取消、超时、强杀重开与未知提交结果的回归覆盖。
- 基准集中于 `tests/SonnetDB.Benchmarks`，报告绑定版本、机器、语料、命令和负载，禁止把同机粗测当生产性能。

提交前必须在最终待提交工作树执行与 CI 相同的格式检查：

~~~powershell
dotnet restore SonnetDB.slnx
dotnet format SonnetDB.slnx --verify-no-changes --no-restore --severity warn --exclude extensions/
~~~

格式检查失败时先修复并重跑；检查通过后如果继续修改，提交前必须再次运行。未取得 PASS 不得执行 git commit；不得降低检查级别或以未来 CI 代替提交前检查。不得把 bin/、obj/、.nupkg 等构建产物提交到仓库。

## 7. PR、issue 和交接

- 提交用 Conventional Commits `type(scope): summary`。每个 PR 围绕一个交付或缺口，说明变更、路线、测试、兼容性，并更新 [CHANGELOG.md](CHANGELOG.md) 的 [Unreleased]，只记录实际变化。
- 获授权处理普通代码 issue 时，完整实现并完成必要代码验证后回复范围、提交或 PR、验证结果再关闭。部分实现说明已做、缺口和后续，保持开放。发布、NuGet、部署和现场验收独立记录，只有 issue 明确针对这些结果时才按相应合同判断。
- 每次会话结束前更新根 HANDOFF.md，记录日期与时区、分支与提交、完成及未完成、验证、风险和授权边界、下一顺序、进程及临时资源。核对最终工作树，受并发改动影响时保留现场并说明原因。

## 8. 按任务找入口

核心与持久化在 `src/SonnetDB.Core`，Server 在 `src/SonnetDB`。驱动、EF、CLI、Studio、协议见 `src/` 对应项目。前端见 `web/`，扩展、样例、测试、工程脚本分别见 `extensions/`、`samples/`、`tests/`、`eng/`。

- Windows C/Java、JNI、FFM 和 CMake 验证用 [sonnetdb-connectors-cmake](.agents/skills/sonnetdb-connectors-cmake/SKILL.md)。
- Go、Rust、Python 或 Linux 连接器需要 Docker 时用 [sonnetdb-docker-language-build](.agents/skills/sonnetdb-docker-language-build/SKILL.md)。单独区分编解码、原生 ABI 与真实 quickstart 的结果。
