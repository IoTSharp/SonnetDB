# 木垒抓拍图向量检索隔离验证与上线方案

2026-12-01（Asia/Shanghai）。SonnetDB GitHub `main` 的验证提交为 `00da08bd9c9f365a7ce7b28ed06cd77fac3dda66`。TOLNSD 源码审阅基于 `master` 的 `fe42bc9867af9aa89d0ff8529bdb3e06ed924060`，开始时其 SonnetDB gitlink 为 `8a92a536a242ebaaef8fc6905e024902a9318ae4`。这两个源码基线与木垒当前运行版本分别核验。本轮使用本机隔离数据库、loopback HTTP 和程序合成图片。

## 结论与证据

建议由独立低优先级 worker 读取 TOLNSD 业务认可的当前图片，在本地使用 SigLIP2 INT8 生成向量，将派生索引放在独立 SonnetDB 数据库目录。木垒首选 managed HNSW。查询结果先经过 TOLNSD 的当前图片解析和权限检查，再展示或者取图。独立部署边界允许单独限制推理资源、停止补录、撤回检索和重建索引。

| 项目 | 状态 | 证据 |
| --- | --- | --- |
| Server 源码构建 | PASS | 提交归档及两个依赖子模块在独立目录构建，.NET SDK 11.0.100，Release Server 0 警告、0 错误。整套 Server 测试项目初次编译到 280 秒超时，结果 UNKNOWN。 |
| 真实模型中文文搜图 | PASS | 红色货车、蓝色公交、黄色挖掘机和路边树木四类合成样本，四条中文查询均命中对应源图首位。首位分数分别为 0.12982、0.11055、0.08535、0.12385，样本集只含四张索引图。 |
| 真实模型图搜图 | PASS | 四张改变位置、亮度或背景的独立示意变体均命中对应源图首位。首位余弦分数为 0.96283、0.98699、0.98392、0.98766。 |
| 原图和权限 | PASS | 搜索、取图使用只读身份，四张源图逐一做 SHA-256 对拍。匿名读取内容返回 401，只读身份摄取及删除返回 403。显式固定对象版本生成 768 维单位向量成功。 |
| 存量、新增、重复、替换、删除 | PASS | 先写入一张未启用派生处理的对象，再启用后写入三张新图。补录读到全部四张，新增一条任务、跳过三条。重复写和更新后均只见一个逻辑命中，更新后内容字节与本次上传一致，删除后搜索不再返回该对象。 |
| 已领取任务强杀恢复 | PASS | 执行期限设置为 15 秒，租约另留 30 秒。子进程在 `processing`、尝试次数 1 时被强杀，重开初始仍显示 `processing`，54.76 秒后同一对象版本以第 2 次尝试完成，原索引身份保持一致。默认执行期限 120 秒，租约可达约 150 秒。首轮只观察了 15 秒，未覆盖租约期限。 |
| 忙时退让原型 | PASS | Windows 本地受控 CPU 工作测得 0.991 核，SQLite 夹具争锁等候 93.68 ms，业务积压及心跳过期使用注入值。CPU、锁等待、积压任一过高或信号缺失/过期均暂停领取，连续三次平稳再恢复。编码后再次超限不提交，重开保留待发布进度，旧代际不能发布，删除标记隐藏结果。此项是独立调度原型。 |
| TOLNSD 与 SonnetDB 的实际联调 | NOT_RUN | 归档换键、应用角色和现有业务监控入口完成源码审阅。JPEG 归档、搜索代理权限、保留清理与忙时信号联合验收仍需在隔离 TOLNSD 副本执行。 |
| ARM64 运行与性能 | NOT_RUN | Release 输出已核对 Linux ARM64 ONNX Runtime 和 SkiaSharp 原生库。可用 Docker host 为 amd64，本机存量 ARM64 SonnetDB 镜像使用 .NET 10，当前源码使用 .NET 11。临时 ARM64 runtime 下载超时，备用地址返回 404。鲲鹏 920 的时延、图片吞吐、RSS 和对业务影响均待实机测量。 |

测试环境将 Windows Server 进程约束在两个逻辑 CPU，实际使用 ONNX Runtime 1.32.0、SkiaSharp 4.158.0、CPU EP 和 managed HNSW。冷视觉对象 embedding 约 5.10–5.62 秒，首次中文检索约 7.19 秒。四条热中文 HTTP 查询为 1.55–2.37 秒，四条热图搜图 HTTP 查询为 2.94–5.53 秒。数据集和样本数适于确认功能，本次不据此计算 P95、目标吞吐或真实数据召回率。

四类候选词对四张图的相似分数可以形成辅助标签。公交和挖掘机在同图不同候选词之间的第一、第二名分差约 0.0040 和 0.0046。 若直接采用文档示例的 `minScore=0.2`，本轮四条中文查询的首位都会被过滤。图搜图和文搜图应分别标定阈值。先保留候选与分数，再使用独立样本标定分类阈值和拒识。图像解码、尺寸、内容摘要、业务归属和原件版本检查用于来源鉴别。车牌、轴数、超限和原始证据真实性分别沿用各自的业务判定。

## 可复用接口与需补齐的部分

| 能力 | 当前实现及接入边界 |
| --- | --- |
| 原生向量索引 | Document 持久 HNSW、余弦距离和精确回退可保存派生文档。专用语义 API 使用 profile 隔离、`search/text`、`search/image`、`similar-by-id`、源对象 metadata/tag 预过滤、查询预算和 explain。依赖版本为 USearch 2.26.6，平台检查只允许 Windows/Linux x64 和 macOS ARM64，木垒 Linux ARM64 走 managed HNSW。 |
| Embedding | 可直接复用 `IMultimodalEmbeddingProvider` 的图像和文本共享向量空间。对象 API `POST /v1/db/{db}/semantic/embeddings/object` 要求 `versionId` 或 `eTag`，返回向量及已解析身份，本身不建索引。Server 统一的 `LocalOnly` 限制和审计可作参考，调用会写 30 天保留的审计 KV 并同步 WAL，因此该接口即使用只读角色也会带来审计写入。 |
| 内置对象处理 | 支持桶级异步摄取和补录、版本去重、持久任务、租约和删除同步。当前 WorkerCount 限定 1–4，缺少依据 CPU、业务负荷或 SQL 锁等待热暂停的准入。SigLIP2 provider 使用同步 `session.Run`，当前 token 在推理前后检查，现有调用对运行中的 ORT kernel 没有硬中止。 |
| TOLNSD 对象 | 图片桶默认 `vehicle-recognition`，`s3://bucket/key` 是存储引用。应用记录逻辑图片地址，照片和衍生证据有业务 ID、视角和类型。媒体读取返回 ETag、SHA-256、VersionId。应用启动为图片桶启用缩略图时保留原有异步语义开关，此开关的实际现场值待独立读回。 |
| 版本和保留 | 以业务时间计龄，原件 30 天。满足条件后改用独立内容寻址 JPEG95 键，`VehicleImageArchives` 的 CAS 决定当前表示。普通图片以 180 天为目标且受磁盘水位影响，重点图片至少 180 天。业务读取旧逻辑地址会解析当前表示，过期返回 HTTP 410。冻结上传的旧表示按其真实身份返回已退休状态。 |
| 权限 | 当前 TOLNSD 车辆流水和原始数据入口使用 `admin,user`，具体图片仍由该业务入口定位。SonnetDB 数据库 Read/Write/Admin 并不携带 TOLNSD 的业务范围。搜索面通过应用后端校验角色和候选记录范围，端用户不持有数据库令牌，列表不直接给出内部对象地址、对象密钥或向量。 |

派生索引的逻辑键使用站点、流水或可核准的采集标识、图片角色、逻辑图片标识和模型 profile。实际表示保存桶、键、VersionId、真实 SHA-256、业务时间和代际。相同 SHA 与 profile 可以复用编码，具备不同业务归属的图片仍保留各自权限及生命周期。迟到或出现录像、RTSP 候补、车头/侧身/尾部证据时按现有冻结身份及角色路由。首批仅进已核准的车辆抓拍图。

历史读取按 `(业务时间, 稳定 ID)` 推游标，游标和入队事务一起确认，引入重叠回看或基于版本的增量对账以覆盖晚到修订。对新增捕获、归档替换和到期，优先从持久业务事件领取，并用有界增量对账补漏。写索引前重核授权业务记录及当前表示。源已变更就回收旧租约并推进新代，过期或删除先写逻辑删除标记，再异步删向量和保留的派生数据。查询展示和下载前都复核当前代和权限，覆盖异步窗口中的陈旧候选。原件转换和到期测试要同时检查旧索引、取图链接、预览和模型换代残留。

## 模型及 ARM64 复测

- 首选实测的 SigLIP2 Base/16 224 INT8 双编码器，768 维。Google 原模型卡列 Apache-2.0。实测从 `onnx-community` 固定修订 `ba1f3b0843f24bc5417d38e19c37b287d719b2f4` 下载。该镜像卡声明来源但未单列 license 字段。现场分发时核对该导出链与 NOTICE，优先由官方 Apache-2.0 权重可重复导出，模型、tokenizer 和预处理纳入同一版本记录。[Google 原模型](https://huggingface.co/google/siglip2-base-patch16-224) · [ONNX 导出](https://huggingface.co/onnx-community/siglip2-base-patch16-224-ONNX/tree/ba1f3b0843f24bc5417d38e19c37b287d719b2f4)
- 中文备选 OFA-Sys Chinese-CLIP ViT-B/16。上游代码仓库的 MIT 文件已核对，当前 Hugging Face 权重卡未列单独许可。需补齐权重与分发授权，并另做 WordPiece/BERT tokenizer、预处理和 tensor 合同适配及模型质量验证。[上游 MIT 文件](https://github.com/OFA-Sys/Chinese-CLIP/blob/master/MIT-LICENSE.txt) · [权重卡](https://huggingface.co/OFA-Sys/chinese-clip-vit-base-patch16)
- 本次实测三个文件共约 365 MiB，均按上游 LFS SHA-256 校验。文本权重 `3a0603d3a00c05a80a6ded4743c16aaac7b1e62cdcc7e362e7ce418659b96400`，视觉权重 `0dd31785a2713f1113ef2272472165c69d580473dae38d7b47568ac587795e70`，tokenizer `61a7b147390c64585d6c3543dd6fc636906c9af3865a5548f27f31aee1d4c8e2`。每百万个 float32 原始向量约 2.86 GiB，Document 序列化、HNSW、WAL 和重建余量另测。
- 现有硬件记录为两路鲲鹏 920 3210、48 物理核、2 NUMA、ASIMD 与 dot-product，缺少 i8mm/SVE。旧记录中另有 Tomur 推理，因此分配哪组核心之前要核对现有 cpuset、业务容器和当前 NUMA 拓扑。用同型隔离机依次测单 worker 的 1/2/4 线程，报告冷启动、单图 CPU 时间、P50/P95/P99、吞吐、RSS、I/O 及 managed HNSW Recall@K 和索引构建代价。实机加测空闲、业务峰值、归档并行和进程恢复。安装包以同版本 linux-arm64 运行并验证 native provider。 [木垒现有硬件记录](D:/Uixe/TOLNSD/docs/mulei-ai-capacity-and-deployment.md)

## 动态准入、指标与启用顺序

worker 单独进程及 cgroup，首轮 1 worker、单 NUMA、上限 2 核，同节点保留业务余量。配置 ORT intra-op 1–2、inter-op 1，关闭线程自旋以减少空闲争用，配低 `CPUWeight`、固定硬配额和内存罩。读取和写派生索引分开做限流，图片解码及模型推理在数据库事务之外进行。若需要给正在执行的单图设硬上限，由独立推理子进程提供取消边界并使用持久租约恢复。

每 5 秒采样，CPU 取相关 cpuset 或 NUMA 的短窗占用与 PSI，锁等待以与业务同窗口的 SonnetDB `sonnetdb.sql.lock.wait.duration` 和 `sonnetdb.lock.wait.duration` 为入口，业务使用称重合成延迟、入口积压最老年龄以及既有业务 SLO。配合 SQL 准入等待、存储 PSI、备份和图片归档状态判断。指标未采到、变陈旧或样本不足时暂停后台领任务，避免把缺数据当成零等待。每张图领取、读取与发布前检查一次，不提前领取长批次。

隔离原型用 CPU 65%、锁等待 20 ms、积压 2 s 作为暂停例值，连续三次 CPU ≤45%、锁等待 ≤5 ms、积压 ≤0.5 s 才恢复。这些值是夹具输入，现场以业务基线和 SLO 标定。先限制补录一张一查，不抢占新增队列，预设每轮条数、字节、耗时、最大尝试次数和退避。暂停期间可继续处理轻量的失效标记，让读路径及时看不到过期结果。

| 阶段 | 启用及验收 |
| --- | --- |
| 0. 隔离 | 将真实部署所用的 TOLNSD 程序配到独立库和测试桶。跑原始→JPEG→删除／410、跨角色、冷启动后强杀恢复、stale metric 和单元限流。收集 idle/busy 两档的业务基线与 ARM64 模型指标。 |
| 1. 影子 | 仅采集准入信号，运行时开关仍关闭识别与查询。对业务延迟、锁等待和队列阈值验收后短窗启用少量新增抓拍，记录暂停原因及恢复时间。 |
| 2. 只读试用 | 给限定业务用户开启受权的图搜图及中文文搜图，按端到端 SLO、失效版本数、误标率、Recall@K/nDCG 和拒识比例验收。两份测试集分开记录合成与授权脱敏结果。 |
| 3. 历史补录 | 用持久游标从近期小时间窗扩展，先保证新增及时处理，根据可持续净吞吐和普通/重点剩余保留期决定范围。后台吞吐应满足 `有效处理率 > 新增速率` 才能持续压降积压。 |

拟提供独立热开关 `SearchEnabled`、`IngestionEnabled`、`BackfillEnabled` 和 `EmergencyPause`。它们属于待实现的接入层。出现业务 SLO 恶化先停历史、再停新增及推理，按权限和版本问题关闭查询。关闭后通过独立目录/容器卸载派生服务，业务图片仍由现有归档读取路径处理。模型升级使用独立 profile 和审核后的读别名，回切时按当前表示和删除标记复核旧索引，防止旧索引恢复已过期图。

监控至少包括准入原因与指标时龄、暂停响应及暂停占比、来源/索引版本错配数、未授权命中数、过期命中数、pending/leased/failed 数及最老年龄、重试和逾期租约、模型和索引代际、图像吞吐、推理和检索延迟、RSS、CPU throttle/PSI、索引磁盘和回填进度。业务延迟与后台活动要用共同时间基线记录。

## 复核入口

- [SonnetDB 固定提交](https://github.com/IoTSharp/SonnetDB/tree/00da08bd9c9f365a7ce7b28ed06cd77fac3dda66) · [语义图片和工业图片样例](../semantic-image-search.md) · [向量检索](../vector-search.md) · [对象 embedding](../semantic-embedding-providers.md)
- [图片保留与 JPEG 归档](D:/Uixe/TOLNSD/docs/vehicle-image-retention-policy.md) · [TOLNSD 归档读取](D:/Uixe/TOLNSD/TOLNSD/Services/ArchivedVehicleMediaStorage.cs) · [木垒性能历史记录](D:/Uixe/TOLNSD/docs/mulei-sonnetdb-performance-analysis-20260831.md)
- 真实 HTTP 功能阶段根 PID 13904，子进程 56636/75864，标准输出 SHA-256 为 `6e7a83c87807ded861f707763b0887d760ed166212af3213ddf7209de4011343`。强杀与生命周期复跑根 PID 64384，子进程 17752/75696，标准输出 SHA-256 为 `8ce7fe9b1045de7ad8a7732f90d72840b1b1afd95278aa5bda0e12482706cb9e`。独立准入原型 PID 77048，Server 构建 PID 45436。Cordonix 的运行回执均显示子进程清理后为 0。
