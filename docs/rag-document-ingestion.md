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
| XLSB | `application/vnd.ms-excel.sheet.binary.macroenabled.12` | 当前 AOT 合同显式拒绝，请先转换为 XLSX 或 CSV |
| CSV、TSV | `text/csv`、`text/tab-separated-values` | ExcelDataReader 按行提取分隔值 |
| ODT、ODS、ODP | OpenDocument MIME | OfficeIMO.OpenDocument 提取段落、工作表行和幻灯片 |
| RTF | `application/rtf` | OfficeIMO.Rtf 提取纯文本段落 |
| EPUB | `application/epub+zip` | OfficeIMO.Epub 按 spine 章节提取文本 |
| MOBI、AZW、AZW3、PRC | `application/x-mobipocket-ebook` | OfficeIMO.Mobi 转换为受限 EPUB 后提取章节 |
| FB2、FB2.ZIP | `application/x-fictionbook+xml` | OfficeIMO.Fb2 转换为受限 EPUB 后提取章节 |
| CHM | `application/vnd.ms-htmlhelp` | OfficeIMO.Chm 提取帮助主题、目录顺序和内部路径 |
| HTML、XHTML | `text/html`、`application/xhtml+xml` | AngleSharp 解析可见正文，不执行脚本或外部资源 |
| PNG、JPEG、BMP、GIF、WebP | 对应图片 MIME | Tesseract.Managed 使用 `eng` 与 `chi_sim` 模型做受限 OCR |
| 纯文本、Markdown、JSON、XML、NDJSON | 对应文本 MIME | 严格 UTF-8 或 UTF-16 文本读取 |

默认单文件最大 16 MiB，文档页、幻灯片、工作表和章节最多 4,096 个，段落、正文块和表格行最多 100,000 个，抽取文本最多 4 MiB。压缩包解压总量默认最多 32 MiB，Server 一次最多接收 32 个对象源和 64 MiB 总源字节。图片 OCR 默认最多 12,000,000 像素和 30 秒解析期限。

PDF 解析使用 PdfPig，支持常见页面树、字体、ActualText 和过滤器。JBIG2、JPEG2000 或损坏字体无法抽取时会失败或跳过不确定内容。扫描 PDF 页面不会自动把图片当正文，调用方应先使用图片 OCR 入口生成可审计文本。

所有读取器都禁止脚本和外部资源。XML 禁止 DTD 和外部实体，HTML 不创建浏览上下文，CHM 不启动 Windows Help Viewer。每个读取器都检查取消令牌、字节、展开、字符、条目和内容计数预算。解析器异常会被转换为脱敏的固定错误信息。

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

XLibur 只负责 XLSX 读取。XLS 继续使用 Apache-2.0 的 DotnetPoi.Legacy，XLSB 当前明确拒绝并要求先转换为 XLSX 或 CSV。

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
