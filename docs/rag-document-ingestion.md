# RAG 文档摄取

SonnetDB 的 RAG 文档解析位于 `SonnetDB.DocumentParsing`。该项目由 CLI 和 Server 引用，基础存储引擎 `SonnetDB.Core` 不引用解析器项目。

## 文本快照合同

解析器先把一个固定版本的源对象转换为 `RagDocumentTextSnapshot`。快照包含以下信息

- `documentId` 作为跨源版本保持稳定的内容身份
- `parserId` 和 `parserVersion`
- `sourceHash`、`mimeType`、`objectVersion` 和 `sizeBytes`
- `modality`、PDF `pageCount`、段落计数和完整文本
- 按源顺序排列的 `blocks`

每个文本块携带 `SemanticContentSourceLocation`。PDF 使用 `pageNumber`，DOCX 普通段落使用 `paragraphNumber`，表格段落同时使用 `tableNumber`、`rowNumber` 和 `columnNumber`。其它来源使用幻灯片、工作表行、章节、帮助主题、图片或网页类型。

`RagDocumentParser.CreateManifest` 再把快照转换为既有 `SemanticContentManifest`。它为每个文本块使用确定性 `RagTextChunker` 分块，给 chunk 复制来源位置，并记录 `parserId` 和 `parserVersion`。向量仍由既有 embedding profile 生成。

## 支持格式和边界

| 格式 | MIME | 解析结果 |
| --- | --- | --- |
| PDF | `application/pdf` | PdfPig 提取页面文本和页号，支持字体映射、ActualText 和受限过滤器 |
| DOCX | `application/vnd.openxmlformats-officedocument.wordprocessingml.document` | Open XML SDK 提取段落、表格单元格和部件位置 |
| DOC | `application/msword` | DotnetPoi.Legacy 提取 Word 97–2003 主正文 |
| PPTX | `application/vnd.openxmlformats-officedocument.presentationml.presentation` | Open XML SDK 按幻灯片提取文本 |
| PPT | `application/vnd.ms-powerpoint` | DotnetPoi.Legacy 提取 PowerPoint 97–2003 文本块 |
| XLSX | `application/vnd.openxmlformats-officedocument.spreadsheetml.sheet` | XLibur 按工作表行提取单元格值，保留共享字符串和公式可读值 |
| XLS | `application/vnd.ms-excel` | DotnetPoi.Legacy 按工作表行提取单元格值 |
| XLSB | `application/vnd.ms-excel.sheet.binary.macroenabled.12` | OfficeIMO.Reader.All 在有界读取器中接管，读取前仍受输入、字符和取消预算约束 |
| CSV、TSV | `text/csv`、`text/tab-separated-values` | 内置有界分隔文本读取器按行提取字段 |
| ODT、ODS、ODP | OpenDocument MIME | OfficeIMO.OpenDocument 提取段落、工作表行和幻灯片 |
| RTF | `application/rtf` | OfficeIMO.Rtf 提取纯文本段落 |
| EPUB | `application/epub+zip` | OfficeIMO.Epub 按 spine 章节提取文本 |
| MOBI、AZW、AZW3、PRC | `application/x-mobipocket-ebook` | OfficeIMO.Mobi 转换为受限 EPUB 后提取章节 |
| FB2、FB2.ZIP | `application/x-fictionbook+xml` | OfficeIMO.Fb2 转换为受限 EPUB 后提取章节 |
| CHM | `application/vnd.ms-htmlhelp` | OfficeIMO.Chm 提取帮助主题、目录顺序和内部路径 |
| HTML、XHTML | `text/html`、`application/xhtml+xml` | AngleSharp 解析可见正文，不执行脚本或外部资源 |
| PNG、JPEG、BMP、GIF、WebP | 对应图片 MIME | Tesseract.Managed 使用 `eng` 与 `chi_sim` 模型做受限 OCR |
| 纯文本、Markdown、JSON、XML、NDJSON | 对应文本 MIME | 严格 UTF-8 或 UTF-16 文本读取 |

### OfficeIMO.Reader.All 扩展格式

除上表中已经由 SonnetDB 专用读取器处理的格式外，`SonnetDB.DocumentParsing` 还接入 `OfficeIMO.Reader.All` 4.1.0 的本地有界读取器。文件扩展名会路由到内部 MIME `application/x-sonnetdb-officeimo`，快照继续记录源摘要、对象版本和来源块。对象声明的具体 MIME 仍参与匹配，无法映射的通用二进制 MIME 会在解析快照中使用这个内部类型。

| OfficeIMO 格式族 | 当前接入的扩展名 |
| --- | --- |
| AsciiDoc、LaTeX、TOML、Jupyter | `.ad`、`.adoc`、`.asciidoc`、`.latex`、`.tex`、`.toml`、`.ipynb` |
| Access、DBF/xBase | `.accdb`、`.dbf` |
| DjVu、XPS/OpenXPS | `.djvu`、`.xps`、`.oxps` |
| DocBook、OPML | `.docbook`、`.opml` |
| Apple iWork、OneNote | `.pages`、`.numbers`、`.key`、`.one`、`.onepkg` |
| Email 本地文件 | `.eml`、`.emlx`、`.mbox`、`.mht`、`.mhtml`、`.msg` |
| Microsoft Project、Publisher、Visio | `.mpp`、`.mpt`、`.mpx`、`.pub`、`.vsd`、`.vsdx`、`.vssx`、`.vssm`、`.vstx`、`.vstm`、`.vsdm` |
| 字幕、vCard | `.srt`、`.ssa`、`.ass`、`.sub`、`.vtt`、`.vcard`、`.vcf` |
| 源代码 | `.c`、`.cpp`、`.h`、`.hpp`、`.cs`、`.csproj`、`.fs`、`.fsproj`、`.java`、`.js`、`.jsx`、`.ts`、`.tsx`、`.py`、`.rs`、`.sh`、`.ps1`、`.bat`、`.cmd` |
| 压缩和归档 | `.zip`、`.7z`、`.rar`、`.rar5`、`.cab`、`.msi`、`.tar`、`.tgz`、`.gz`、`.xz`、`.bz2`、`.zst`、`.rpm`、`.deb`、`.cpio`、`.wim`、`.xar`、`.pkg` |
| 漫画归档 | `.cbz`、`.cb7`、`.cbr`、`.cbt` |

OfficeIMO 读取器从内存字节执行，不创建临时文件，不启动 Microsoft Office，不执行脚本，不访问网络。当前调用方显式关闭密码输入，邮件、地址簿、浏览器数据、Google Workspace 和 OCR provider 不因安装 `Reader.All` 自动启用。归档中的嵌套对象仍受本地读取器的展开数量、展开字节、递归深度和总字符预算约束。

格式支持表示能够生成 SonnetDB 文本快照，不代表 OfficeIMO 的所有编辑、转换、版式渲染、邮件存储恢复或固定页面输出能力已经成为 SonnetDB 的产品合同。`layout` 目前仍只对文档摄取章节、表格表头和文本 PDF 坐标表格使用 SonnetDB 专用处理。

### 下一阶段技术路线

下一阶段围绕三项可量化指标推进。表格向量成本、复杂文档阅读顺序和真实工程语料质量。

#### 表格向量成本

- 以行级向量作为默认检索单元，保留单元格级页、表、行、列引用。
- 同一表格的表头、首列设备型号和数据列在摄取时生成可复用的行上下文，避免每个单元格都单独生成向量。
- 对查询命中的行按需展开单元格引用，保持 ParentContext 的授权和 generation 边界。
- 对比当前整页、单元格和行级三条路径的向量数、输入字符、Recall@K、引用准确率、混引率和真实 token 成本。

#### 复杂文档阅读顺序

- PDF 多栏文本按页内坐标、栏边界和标题位置建立有界阅读顺序。
- DOCX、PPTX、ODT 和 OfficeIMO Reader 结果保留部件、页、幻灯片、标题路径和表格容器。
- 处理页眉页脚、脚注、尾注、目录、浮动图形、文本框和跨页表格时保持来源定位，不把猜测的顺序当成事实。
- 每一种顺序策略都保留默认路径回退，证据不足时返回原始顺序并记录诊断。

#### 真实语料质量

- 选择经过授权的工程手册、参数表、检修规程、设计说明和图纸文字作为固定评测集。
- 逐条记录正确引用、错文档、混引、步骤完整性、表格行列准确率、解析失败、向量规模、耗时和 token 成本。
- 真实 embedding provider、真实模型质量和账单单独记录，不用词频 fixture 结果替代。

#### 设计图、工程图和 CAD

OfficeIMO 当前可覆盖 Visio 文件和部分固定版式文档。DWG、DXF、DGN 等 CAD 工程图需要独立的原生解析合同，不能因为文件可以转换成 PDF 就宣称已经支持 CAD。

下一阶段先建立 CAD 只读摄取边界。优先识别图纸版本、图幅、比例、单位、图层、布局/视口、块引用、文字、标注、表格、标题栏和坐标范围。每个引用保留文件、布局、图层、实体类型、句柄或稳定实体身份以及可选的几何包围盒。

CAD 路径需要分别评估 DWG、DXF、DGN 的许可证、NativeAOT、跨平台、恶意文件预算和真实样本兼容性。默认不执行脚本、不加载外部引用、不解析网络路径、不写回原图。图纸预览和 OCR 属于派生证据，必须与原生文字、几何和人工验收分开记录。

默认单文件最大 16 MiB，文档页、幻灯片、工作表和章节最多 4,096 个，段落、正文块和表格行最多 100,000 个，抽取文本最多 4 MiB。压缩包解压总量默认最多 32 MiB，Server 一次最多接收 32 个对象源和 64 MiB 总源字节。图片 OCR 默认最多 12,000,000 像素和 30 秒解析期限。

PDF 解析使用 PdfPig，支持常见页面树、字体、ActualText 和过滤器。JBIG2、JPEG2000 或损坏字体无法抽取时会失败或跳过不确定内容。扫描 PDF 页面不会自动把图片当正文，调用方应先使用图片 OCR 入口生成可审计文本。

所有读取器都禁止脚本和外部资源。XML 禁止 DTD 和外部实体，HTML 不创建浏览上下文，CHM 不启动 Windows Help Viewer。每个读取器都检查取消令牌、字节、展开、字符、条目和内容计数预算。解析器异常会被转换为脱敏的固定错误信息。

## 知识库预处理

在 CLI 的 `documents[]` 或 Server 的对象 `sources[]` 中按文件设置 `"preprocessing": "layout"`。省略或传入 `null` 时沿用原读取方式。未知值、未支持的格式或对网页 URL 设置预处理都会报错。处理在 SonnetDB 的 C# 解析层内完成，保持原 MIME 类型，无需额外服务、模型和专用中间文件。

| 输入 | 模态与解析器 | 处理与定位 |
| --- | --- | --- |
| 文本 PDF | Document，`sonnetdb.pdf-layout` | 过滤证据充分的重复页边，保留物理页码和空页计数。规则表格按单元格继承表头并保留页、表、行、列 |
| DOCX | Document，`sonnetdb.docx-layout` | 按 Heading1–6 或直接标注的大纲 0–5 级合并正文，略过独立页眉页脚部件，保留脚注、尾注及单元格的表、行、列、段落定位 |
| Markdown | Text，`sonnetdb.markdown-layout` | 根据 ATX 标题分节，识别围栏代码与管线表，保留起始段号和已识别表格的表号、行号 |
| XLSX、CSV、TSV | Document，`sonnetdb.spreadsheet-layout` | 以每张工作表或分隔文件的首个非空行为候选表头，保留工作表名、序号和数据行号 |

CLI bundle 中的 `documents` 示例。混合输入的 profile 需要同时支持 `Text` 和 `Document`。

```json
[
  { "path": "D:/manuals/repair.docx", "documentId": "pump/repair", "preprocessing": "layout" },
  { "path": "D:/manuals/checks.md", "documentId": "pump/checks", "preprocessing": "layout" },
  { "path": "D:/manuals/specs.xlsx", "documentId": "pump/specs", "preprocessing": "layout" },
  { "path": "D:/manuals/guide.pdf", "documentId": "pump/guide", "preprocessing": "layout" }
]
```

Server 的 `sources` 数组使用相同字段。下面是一个数组元素，版本号应替换为对象存储中的实际版本。

```json
{ "bucket": "manuals", "key": "pump/ratings.csv", "versionId": "v1", "documentId": "pump/ratings", "preprocessing": "layout" }
```

摄取会发布完整期望快照，务必保留其它仍需索引的源。可以先按 [CLI 合同](rag-cli.md) 做 `--dry-run`。切换预处理会改变解析器身份、正文和部分块 ID，离线向量需重新核对绑定。恢复任务使用已冻结的快照。

### 标题与阅读顺序

同一节中的短段按源顺序合并，默认目标为 800 个 UTF-16 字符。标题路径放入正文开头，让“泵站 / 检修”和“泵站 / 启动”下的同一行文字带上不同语境。超过 266 字符的标题路径只收录一次，避免反复扩张。独立表格行和围栏代码不与邻近正文拼接。长块仍由通用 chunker 拆分，后续片段不保证重复表头或标题。

偏移对应处理后的快照文本。合并后的正文定位到第一个正文段落。Markdown 中标题、空行分隔的段落、围栏和展开后的每条表格数据行都占一个块号。Markdown 为有限语法，保留正文中的链接字符串，不跟随链接。

Markdown 和 DOCX 的 `layout` 为同一最内层标题下的块记录标题段号 `ParentSectionNumber`，拆成多个子块后沿用这个编号。SDK 可缩小子块，检索时通过[父章节上下文](rag-search-fusion.md#按需返回父章节上下文)恢复邻近步骤。启用检索扩展本身不会调用向量模型。改变摄取分块参数则可能增加建库成本。

```csharp
var result = RagDocumentParser.CreateManifest(snapshot, profile,
    new RagTextChunkingOptions { MaxCharacters = 256, OverlapCharacters = 32 },
    cancellationToken);
```

Markdown、DOCX 和 PDF 的 `layout` 解析器版本为 `3`，其余解析器保持 `2`。按 `RagDocumentParser.GetParserVersion(parserId)` 核对。旧 generation 仍可查询，缺少章节编号时只返回原命中。重新摄取后才有新元数据。新版本不改变旧任务的冻结清单。

### 参数表和列名

例如 `型号,额定电压,额定电流` 下的一行 `AB7,24V,5A` 会生成以下独立文本，字段之间以制表符分隔。

```text
型号: AB7	额定电压: 24V	额定电流: 5A
```

- Markdown 管线表要求列名非空且唯一、分隔行每列至少三个连字符、数据等宽。支持对齐标记、转义管线和无外框表。最多展开 128 列，表头行最长 4,096 字符。复杂链接、内联代码、HTML、列数不一致等情况保留整块原文。表头记第 1 行，分隔行不计，数据从第 2 行开始。
- XLSX、CSV、TSV 的 `layout` 适用于首行是列名的单表资料。表头需有 2–256 列，每列至多 128 字符，含字母或汉字、无控制字符，去首尾空白后不区分大小写且唯一。重复或缺失列名、单行表都保留原文。遇到列数变化时从该行起停止套用表头。工作表之间重新识别。CSV、TSV 只支持单行记录，未闭合引号导致整批失败。无标题数据或同一工作表含多个等宽子表时建议使用默认模式。
- DOCX 继续逐单元格保留精确出处。当前没有推断合并单元格或跨页表格的关系。扩写的标题和列名计入字符预算。

### 文本 PDF 的固定页边内容

只检查内容流首行和末行。相同候选需在至少 3 页出现且覆盖至少 75% 的非空页，位于上下 6% 且距离边缘最多 48 磅。还需同时满足页面尺寸、位置、字号、文字一致，与正文间隔明显、字号小于多数正文字符，并存在不同正文。原始抽取量在过滤前校验。动态页码、旋转页面和证据不足的内容优先保留。多栏顺序和扫描页识别仍沿用原 PDF 边界。

### 文本 PDF 的坐标表格

仅对水平、未旋转、文字顺序与基线一致的页面尝试识别。先逐字核对抽取文本，再按基线和水平间隔分列。表格至少两列，包含一行非空且列名唯一的表头和两行数据。要求各行等宽、列起点偏差不超过 2 磅、行距稳定，并有更大的表头字号或数值、设备编号等列证据。错位、缺列、顺序冲突、紧邻疑似折行或证据不足时保留原文，不推断合并单元格和跨页续表。

每个单元格单独定位。表号从文档首表起连续编号，表头为第 1 行，数据从第 2 行开始，列号从 1 开始。数据格带列名，非首列还带本行首列值。例如 `Pump model: A17` 和 `Pressure (kPa): 12.5` 以制表符连接，引用可定位到 `ratings.pdf page 1 table 1 row 2 column 2`。

单页识别上限为 32,768 个字符或字形、1,024 行和 32 列。表头每格最多 64 字符，数据每格最多 128 字符。超出识别范围保留原文，原始抽取量、展开后的文本和单元格数仍须满足整个文档的预算。密集表格会产生较多向量，使用前可先做 CLI `--dry-run`。

### 解析缓存和移动段落复用

Server 在每个库保留最近一次成功摄取的对象解析快照，限 32 份、合计 2,097,152 个正文字符和 4,096 个块。超额文档正常摄取但不加入缓存。URL 和 CLI 不使用该缓存。

重开时从受保护的 `rag-ingestion-jobs` KV 中读取 `parse:latest` 索引。索引上限 512 KiB，只记录恢复块边界和解析声明所需的信息，正文、来源和父节从对应的已发布清单恢复。游标绑定 stream、revision、generation ID 和解析预算。内存命中与磁盘恢复都要求文档 ID、对象版本与 ETag、实际字节摘要、声明的 MIME、预处理方式和解析器版本一致。每次仍读取对象、校验期望 SHA-256，按当前 profile 创建清单并执行 revision 检查。

同库切换流会替换最近批次。删除的来源不会从旧缓存重新加入，旧代际也不能覆盖新代际。失败批次不替换缓存，缓存缺失、损坏或超限时重新解析。缓存读写各有 2 秒协作期限，保存失败不改变已发布的结果。缓存可丢弃，不能替代对象备份或故障恢复。Server 源摘要的 `parseCacheHit` 表示跳过了解析，`embeddedChunks` 和 `reusedChunks` 分别统计新向量与复用向量。

Server 和在线 CLI 允许同一内容 ID、完整模型合同下的相同正文移动后继续复用向量，采用新位置和新分块 ID。离线 CLI 仍绑定预计算块 ID。直接调用 writer 时，只有向量完全由正文和 profile 决定才应将 `RagIngestionWriterOptions.ReuseMovedText` 设为 `true`，续跑时沿用相同设置。默认值为 `false`。强制重建和更换模型不会沿用旧模型向量。新 generation 仍完整构建索引。

### 本地质量与增量对照

运行 `KnowledgeRetrievalTests` 可复核 3 份工程手册和 5 条人工标注的型号、故障码查询。两条路径采用同一词频向量和全文检索，分别写入独立流，关闭并重开数据库后复查每条首位结果。独立命中要求来源、章节、故障和操作步骤正确，且不混入其它处置。

| 本地固定样例 | 默认 Markdown | layout |
| --- | ---: | ---: |
| 首位命中正确手册 | 5/5 | 5/5 |
| 独立命中目标处置 | 1/5 | 5/5 |
| 混入其它处置 | 4/5 | 0/5 |
| 引错手册或处置 | 0/5 | 0/5 |
| 首次写入向量数 | 3 | 5 |
| 首次向量输入字符数 | 141 | 148 |

同一组手册另用 24 字符的小块把故障标题与处置拆开。下表按同一个索引、同一组查询向量对比返回结果。五条查询均保持原首位命中、分数和定位。只返回子块时命中了正确故障，但没有返回操作步骤。

| 返回方式 | 含正确处置且无混引 | 混入其他处置 | 首次向量数 | 首次向量输入字符 | 五次返回正文字符合计 |
| --- | ---: | ---: | ---: | ---: | ---: |
| 子块，零重叠 | 0/5 | 0/5 | 10 | 143 | 107 |
| 父章节，零重叠 | 5/5 | 0/5 | 10 | 143 | 148 |
| 父章节，重叠 2 字符 | 5/5 | 0/5 | 10 | 158 | 148 |

返回字符量按调用方选择的 `hit.ParentContext?.Text ?? hit.Text` 统计。父章节包含命中，实际序列化时还会携带原命中与引用。此例普通 `layout` 已能完整回答五题，使用更小分块会增加向量数量。

单页 PDF 样例含 3 列、1 行表头和 2 行泵参数。用 `A17 Pressure` 和 `B25 Pressure` 查询，整页路径两次均带入另一台设备的数值。坐标表格路径分别命中第 2、3 行的第 2 列，结果为 12.5 和 37.0 kPa，混引 0/2。首次向量数从 1 增至 9，向量输入从 58 增至 182 个字符。上述字符均按 UTF-16 计数，不能换算为真实模型的 token 或账单。

`RagManagementEndpointTests` 中两节手册首次生成 2 个向量，重复摄取命中解析缓存且未再次调用模型。开头插入独立章节后只生成 1 个新向量，复用 2 个，原目标段号从 5 更新为 7。测试使用本地服务和测试向量。分节可能增加首次建库向量数，列名扩写也会增加输入字符量。生产收益需另测真实工程语料的引用准确率、模型 token、耗时和存储。

## NuGet 组件评估

本次采用的组件均固定在 `Directory.Packages.props`，并在 `SonnetDB.DocumentParsing` 中使用

- `PdfPig 0.1.16`，Apache-2.0，PDF 文本和字体处理
- `XLibur 0.961.0`，MIT，AOT 兼容的 XLSX 工作簿读取
- `DocumentFormat.OpenXml 3.5.1`，MIT，DOCX/PPTX 读取
- `DotnetPoi.Legacy 0.5.0`，Apache-2.0，旧版 DOC/PPT 读取
- `OfficeIMO.Rtf 4.1.0`、`OfficeIMO.Chm 4.1.0`、`OfficeIMO.Epub 4.1.0`、`OfficeIMO.Mobi 4.1.0`、`OfficeIMO.Fb2 4.1.0`、`OfficeIMO.OpenDocument 4.1.0`，MIT，分别处理 RTF、CHM、EPUB、MOBI、FB2 和 ODF
- `AngleSharp 1.11.4`，MIT，网页 DOM 解析
- `Tesseract.Managed 1.2.0`，Apache-2.0，纯托管 OCR
- `Tesseract.Managed.Models.chi_sim 4.1.1`，Apache-2.0，简体中文 OCR 模型

NuGet 依赖图还包含这些组件的明确传递依赖。`Tesseract.Managed` 的 Leptonica.Managed 是 BSD-2-Clause，`ILGPU` 和 `ILGPU.Algorithms` 使用其上游许可文件。依赖许可证和包版本以 NuGet 还原结果及 `THIRD_PARTY_NOTICES.md` 为准。

PdfPig、Open XML SDK、OfficeIMO 和 Tesseract.Managed 已用独立 Windows `win-x64` NativeAOT 探针验证。Server 与 CLI 的正式 AOT 发布仍需 CI 的完整矩阵通过，单独探针不能替代该门禁。

## Excel 组件评估

### XLibur

本轮采用 `XLibur 0.961.0` 处理 XLSX。它是 MIT 许可的 .NET 库，支持 net8/net9/net10/net11，并声明 `IsAotCompatible`。XLibur 的 NuGet 依赖包含其 Open XML fork、OpenMcdf、ExcelNumberFormat、RBush 和 ClosedXML parser。包内 `THIRD-PARTY-NOTICES.md` 记录了来自 dotnet/runtime 的 ZIP 代码和 zlib CRC 逻辑，发布前仍需随依赖许可证门禁一起核对。

XLibur 只负责 XLSX 读取。XLS 继续使用 Apache-2.0 的 DotnetPoi.Legacy。XLSB 由 OfficeIMO.Reader.All 的有界读取器接管，真实 XLSB 语料仍需单独验证表格、宏内容和向量成本。

XLBench 页面在 2026-12-27 更新，使用的 XLibur 是 `0.961.1-rc.39`，Open XML SDK 是 `3.5.1`。公开结果显示 XLibur 在以下场景明显领先。该页面是上游基准证据，语料、机器和运行器由 XLBench 管理，不能替代 SonnetDB 目标语料的本机验收。

| XLBench 场景 | XLibur | Open XML SDK |
| --- | --- | --- |
| Open and read all | 153.57 ms，30.37 MB | 1101.79 ms，633.20 MB |
| Open and read all sheets | 37.89 ms，7.82 MB | 421.48 ms，162.81 MB |
| Create and save | 18.38 ms，3.41 MB | 149.85 ms，134.19 MB |
| Open, edit, recalculate and save | 422.45 ms，124.55 MB | 3596.65 ms，906.26 MB |
| Edit and recalculate | 4.20 ms，1.79 MB | 24.71 ms，9.80 MB |

SonnetDB 还完成了独立 `win-x64` NativeAOT smoke。测试创建、保存、重新读取带字符串、数字和公式的 workbook，输出 `alpha|42|SUM(B1,8)`。正式 CLI 和 Server NativeAOT publish 也在 XLibur 接入后通过，均为 0 warning/0 error。

### Excelize

Excelize 是 Go 项目，BSD-3-Clause 许可，面向 XLSX、XLSM、XLAM、XLTM 和 XLTX，并提供流式读取/写入接口。它不能直接作为 SonnetDB 的 .NET 进程内依赖，当前上游 `go.mod` 要求 Go 1.26。XLBench 公开图表没有 Excelize 数据，因此不能用该页面直接证明它优于 XLibur。

Excelize 的优势是 Go 生态和大型工作簿的流式接口。把它逐行翻写为 C# 不纳入本次方案。逐行移植会复制 OOXML 细节、共享字符串、公式、样式、关系、压缩安全和流式状态机，还要独立维护与上游的差异。当前 XLibur 已提供 C# NativeAOT 兼容实现，公开基准和本机 smoke 均满足现阶段需求。未来若目标语料证明 XLibur 的内存或兼容性不足，应先评估独立 Go helper 或经过协议隔离的进程服务，再决定是否引入跨语言边界。

## CLI bundle

既有 `sndb rag ingest --input bundle.json ...` 保持兼容。bundle 可以继续提供 `snapshot` 和预计算 `vectors`，也可以提供 `documents`

```json
{
  "schemaVersion": 1,
  "profile": {
    "id": "local-document-v1",
    "provider": "fixture",
    "model": "fixture",
    "revision": "1",
    "dimensions": 384,
    "supportedModalities": ["Document"],
    "dataEgressPolicy": { "mode": "LocalOnly", "auditRequired": true }
  },
  "documents": [
    {
      "path": "D:/manuals/guide.pdf",
      "documentId": "manuals/guide",
      "expectedSha256": "..."
    }
  ]
}
```

`documents` 与 `snapshot` 不能同时出现。每个 document 必须指定 `path` 或 `url` 之一。网页读取需要显式 `--allow-web`，只允许默认端口的公网 HTTP(S)，最多 3 次 HTTPS 不降级重定向，不发送 Cookie，不执行脚本，不加载外部资源，解压后响应默认受 16 MiB 限制。普通文件和网页正文都冻结 SHA-256，读取过程中发现不一致会停止。在线 embedding 继续使用原有 `--endpoint`、`--api-key-env`、`--allow-egress` 和 `--audit` 约束。解析摘要写入报告，在线审计只写解析器、hash、MIME、版本和页段计数，不写正文。

## Server 对象摄取

`POST /v1/db/{db}/semantic/rag/ingest` 接收 `RagDocumentSourceRequest` 数组。每个源必须提供 `url` 或 `bucket`/`key` 加 `versionId`/`ETag` 之一，不能同时提供两种来源。请求不能携带文件正文或 provider 配置。Server 对 URL 使用同一套公网 HTTP(S) 限制，对对象先固定并读取版本。完成所有文档解析后才调用 writer 的 `WriteAtRevisionAsync`。任一对象缺失、URL 失败、版本变化、解析失败或预算耗尽都会使本次请求失败，旧 active generation 和已有 pending task 保持不变。

成功结果包含脱敏的源摘要。`/semantic/rag/audit` 也只回读这些摘要和既有管理字段。恢复、丢弃、清理、profile 检查和向量生成沿用已有 RAG 管理合同。
