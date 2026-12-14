<p align="center">
  <img src="web/public/favicon.svg" alt="SonnetDB Logo" width="120" height="120" />
</p>

<h1 align="center">SonnetDB</h1>

<p align="center">Nine data models. One engine. Native semantics for each.</p>

<p align="center">
  <a href="README.md">中文</a> | <a href="README.en.md">English</a>
</p>

[![CI](https://github.com/IoTSharp/SonnetDB/actions/workflows/ci.yml/badge.svg)](https://github.com/IoTSharp/SonnetDB/actions/workflows/ci.yml)
[![CodeQL](https://github.com/IoTSharp/SonnetDB/actions/workflows/codeql.yml/badge.svg)](https://github.com/IoTSharp/SonnetDB/actions/workflows/codeql.yml)
[![Parity](https://github.com/IoTSharp/SonnetDB/actions/workflows/parity.yml/badge.svg)](https://github.com/IoTSharp/SonnetDB/actions/workflows/parity.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)
[![.NET](https://img.shields.io/badge/.NET-10%20%7C%2011-512BD4)](https://dotnet.microsoft.com/)
[![GitHub Release](https://img.shields.io/github/v/release/IoTSharp/SonnetDB?label=Release)](https://github.com/IoTSharp/SonnetDB/releases)
[![VS Code Marketplace](https://img.shields.io/visual-studio-marketplace/v/iotsharp.sonnetdb-vscode?label=VS%20Code)](https://marketplace.visualstudio.com/items?itemName=iotsharp.sonnetdb-vscode)
[![VS Code Extension 0.4.2](https://img.shields.io/badge/VS%20Code%20Extension-0.4.2-007ACC)](https://marketplace.visualstudio.com/_apis/public/gallery/publishers/iotsharp/vsextensions/sonnetdb-vscode/0.4.2/vspackage)

## Online demo and testing accounts

- Demo: <https://iotsharp.online/sonnetdb/admin/login>
- Username: `demo@iotsharp.online`
- Password: `P@ssw0rd`

Only the shared demo account has its username and password restored every 30 minutes. **Regular registered accounts can be used to test the service. Their accounts, passwords, and business data are not reset and are retained long term.** The public demo account can access only the demonstration database.

## 🧩 What Is SonnetDB

**SonnetDB is a single-node, multi-model data engine built with C# and .NET.**

It unifies time-series, relational tables, key-value, JSON documents, full-text search, vector search, object storage, a message queue, and native property graphs — nine kinds of data capability that usually require several separate systems — in one engine accessed through SQL, standard APIs, and management tools.

The core value is **unification**: all nine models retain their native semantics and access patterns while sharing a server process, authorization entry points, and an admin console. Persistence and recovery still have model boundaries: a database backup covers resources within that database directory, while Server SonnetMQ lives in the instance-level `.system/mq` directory and is currently excluded. Restoring one database therefore does not provide a consistent restore of all nine models.

You can embed the engine or run it as a standalone server. The embedded Core supports `net10.0`, and the ADO.NET and EF Core providers target both `net10.0` and `net11.0`. Building Server from this repository requires the .NET 11 SDK. See [Getting Started](docs/getting-started.md).

## 🗂️ Nine Data Models, One Engine, Native Semantics for Each

| Data model | What one engine provides directly | Maturity and boundary |
| --- | --- | --- |
| **Time-series** | Device metrics, industrial telemetry, time-window aggregation, compression, retention | `partial`. Default millisecond precision, batch atomicity, partitioning and physical durability gates remain open |
| **Relational tables** | Business tables, primary keys, indexes, joins, lightweight transactions across tables in one database, foreign keys, EF Core | `partial`. Practical SQL subset, scale, mixed layouts and application NativeAOT remain separate gates |
| **KV / cache** | Device state, sessions, configuration, TTL, prefix scan, atomic operations | `partial`. LSM is the default, capacity, write amplification, cold I/O and hard resource limits remain open |
| **JSON documents** | Document collections, JSON path queries, document indexes, document vector index | `partial`. Mongo-like subset without MongoDB wire, full MQL/BSON, replication or sharding claims |
| **Full-text search** | BM25 ranking, multi-language tokenization, fuzzy search | `partial`. Local parity and budgets exist, relevance quality and million-document gates remain open |
| **Vector search** | Exact fallback, bounded ANN paths and Hybrid Search | `partial`. HNSW-style paths exist, filtered ANN, Frame E2E, Recall@K, quality and fixed hardware remain open |
| **Object storage** | S3-style buckets, multipart upload, range reads, presigned URLs | `partial`. S3/SigV4 is not fully compatible, large-file recovery and complete backup remain open |
| **Message queue** | SonnetMQ topics, consumer groups, push / ack, restart replay | `partial`. At-least-once with OS-flush defaults, instance MQ has a separate backup scope |
| **Native property graph (Graph Beta)** | Vertices, edges, labels, properties, native bidirectional adjacency, SQL/PGQ `GRAPH_TABLE`, and an optional constrained read-only GQL-style embedded entry point | `beta`. Bounded contract only, production, capacity and full language compatibility gates remain open |

The relational SQL surface is a practical subset covering common queries, aggregation, joins, transactions, and multi-model extensions; it is not a full SQL-standard implementation. Graph Beta describes the current native property graph feature scope, not a completed formal Beta semantic/capacity gate or full GQL, Cypher, or Neo4j compatibility. Fixed-hardware, external semantic-comparison, and long-running production gates remain incomplete. Treat the topic docs as the source of truth for each capability's maturity.

### Fourteen Capabilities and Maturity

Beyond the nine native data models, SonnetDB tracks spatial/trajectory, stream processing/subscriptions, CDC/edge synchronization, multimodal AI/RAG, and governance/recovery/observability as five platform capabilities, for fourteen capabilities in total. The [machine-readable evidence index](docs/audits/fourteen-capability-evidence-index.json) records stable IDs, real entry points, roadmap ownership, evidence paths, and boundaries. Public status is limited to `supported`, `partial`, `planned`, `not_planned`, and `beta`; see [Capability Maturity](docs/capability-maturity.md) for the contract. `beta` means a bounded contract is available, not that production gates have passed.

## ⚡ Universal Binary Frame Protocol

3.0 introduced a **universal binary frame protocol** over HTTP/2 covering seven foundational data-plane services (message queue, time-series, SQL, vector, KV, object, and document). These services share one high-throughput channel: time-series bulk writes travel as compact columnar binary, SQL results return in columnar chunks, and vector-search query vectors are carried as native f32 binary. SQL chunking bounds the response encoding buffer; the endpoint still obtains the complete `SelectExecutionResult.Rows` first, so execution and result memory can grow with the data size. Bounded streaming from the executor through the client is not yet available. In the current Graph Beta, M40 #351 adds a constrained single-hop `Expand` at `service=8` on the same endpoint; native property graphs are also accessed through APIs and SQL/PGQ, while other graph operations follow their API/SQL boundaries. REST endpoints are fully preserved for compatibility, and clients can switch freely between `auto` / `frame-http2` / `rest` via the connection-string `Protocol` option.

## 🔌 How To Use It

| Usage mode | Entry point |
| --- | --- |
| Embedded | `Tsdb.Open(...)` opens a database directory in process |
| Server | Docker / HTTP API / Web Admin |
| .NET ecosystem | ADO.NET, EF Core, `IDistributedCache` / EasyCaching provider |
| CLI | `sndb` for local / remote SQL, backup, and maintenance |
| VS Code | [Install the official SonnetDB extension](https://marketplace.visualstudio.com/items?itemName=iotsharp.sonnetdb-vscode) to connect, browse schema, run SQL, and inspect results in the editor |
| Binary frame protocol | High-throughput frame access over HTTP/2 across seven foundational services plus Graph `service=8` single-hop Expand; REST kept for compatibility |
| Device ingest | Built-in MQTT broker (devices publish straight into the DB) + external MQTT client (subscribe to existing EMQX / Mosquitto) |
| Multi-language | C, Go, Rust, Java, Python, VB6, and PureBasic connectors |
| AI / Agent | Web CopilotDock and MCP tool entry points |

## 🚀 Quick Start

### 🧩 Embedded

Create a .NET 10 application and install the Core package.

```bash
dotnet new console -f net10.0 -n SonnetDemo
cd SonnetDemo
dotnet add package SonnetDB.Core
```

Replace `Program.cs` with the example below.

```csharp
using SonnetDB.Engine;
using SonnetDB.Sql.Execution;

using var db = Tsdb.Open(new TsdbOptions
{
    RootDirectory = "./demo-data",
});

SqlExecutor.Execute(db, """
CREATE MEASUREMENT cpu (
    host TAG,
    usage FIELD FLOAT
)
""");

SqlExecutor.Execute(db, """
INSERT INTO cpu (time, host, usage)
VALUES (1713676800000, 'server-01', 0.71)
""");

var result = (SelectExecutionResult)SqlExecutor.Execute(
    db,
    "SELECT time, host, usage FROM cpu WHERE host = 'server-01'")!;

foreach (var row in result.Rows)
{
    Console.WriteLine($"{row[0]} {row[1]} {row[2]}");
}
```

### 🐳 Server

The repo's Docker release workflow builds and pushes prebuilt images `iotsharp/sonnetdb` and `ghcr.io/<owner>/sonnetdb`, which you can pull directly:

```bash
docker run --rm -p 127.0.0.1:5080:5080 -v ./sonnetdb-data:/data iotsharp/sonnetdb:latest
```

Or build the image from source:

```bash
docker build -f src/SonnetDB/Dockerfile -t sonnetdb .
docker run --rm -p 127.0.0.1:5080:5080 -v ./sonnetdb-data:/data sonnetdb
```

Then open:

- `http://127.0.0.1:5080/admin/`
- `http://127.0.0.1:5080/help/`

If `/data/.system` is empty, `/admin/` guides you through the first-run setup for server ID, organization, admin username / password, and an initial static Bearer token.

These examples publish the host port on loopback only. For remote deployment, first initialize an administrator with `SONNETDB_USER` / `SONNETDB_PASSWORD`, verify `needsSetup=false` and authenticated access, then explicitly expose the required interfaces. See [Docker initialization and remote deployment](docs/releases/docker-image.md#首次初始化与远程部署).

### 🔗 ADO.NET

```csharp
using SonnetDB.Data;

using var connection = new SndbConnection("Data Source=./demo-data");
connection.Open();

using var command = connection.CreateCommand();
command.CommandText = "SELECT count(*) FROM cpu";

var count = (long)(command.ExecuteScalar() ?? 0L);
Console.WriteLine(count);
```

Remote mode supports both the `Data Source=` URL form and a PostgreSQL-style connection string:

```csharp
using var connection = new SndbConnection(
    "Host=127.0.0.1;Port=5080;Database=metrics;Username=alice;Password=secret");
connection.Open();
```

### 💻 CLI

```bash
# Install
dotnet tool install --global SonnetDB.Cli

# Use a local database directly
sndb local --path ./demo-data --command "SELECT count(*) FROM cpu"

# Save a profile so you can skip the path next time
sndb local --path ./demo-data --save-profile home --default
sndb connect home --command "SELECT count(*) FROM cpu"

# Connect to a remote server
sndb remote --url http://127.0.0.1:5080 --database metrics --token your-token --repl
```

More CLI, ADO.NET, document-client, embedded, remote, and bulk-ingest examples are in [docs](docs/index.md).

## 📦 Ecosystem Downloads

### VS Code

[![Marketplace Version](https://img.shields.io/visual-studio-marketplace/v/iotsharp.sonnetdb-vscode?label=SonnetDB)](https://marketplace.visualstudio.com/items?itemName=iotsharp.sonnetdb-vscode)
[![Marketplace Installs](https://img.shields.io/visual-studio-marketplace/i/iotsharp.sonnetdb-vscode?label=Installs)](https://marketplace.visualstudio.com/items?itemName=iotsharp.sonnetdb-vscode)
[![Download VSIX 0.4.2](https://img.shields.io/badge/Download%20VSIX-0.4.2-007ACC)](https://marketplace.visualstudio.com/_apis/public/gallery/publishers/iotsharp/vsextensions/sonnetdb-vscode/0.4.2/vspackage)

Search for `SonnetDB` in the VS Code Extensions view, or run:

```bash
code --install-extension iotsharp.sonnetdb-vscode
```

### NuGet

[![SonnetDB.Core Version](https://img.shields.io/nuget/v/SonnetDB.Core?label=SonnetDB.Core)](https://www.nuget.org/packages/SonnetDB.Core)
[![SonnetDB Version](https://img.shields.io/nuget/v/SonnetDB?label=SonnetDB)](https://www.nuget.org/packages/SonnetDB)
[![SonnetDB.EntityFrameworkCore Version](https://img.shields.io/nuget/v/SonnetDB.EntityFrameworkCore?label=SonnetDB.EntityFrameworkCore)](https://www.nuget.org/packages/SonnetDB.EntityFrameworkCore)
[![SonnetDB.Cli Version](https://img.shields.io/nuget/v/SonnetDB.Cli?label=SonnetDB.Cli)](https://www.nuget.org/packages/SonnetDB.Cli)

### Docker

[![Docker Image](https://img.shields.io/docker/v/iotsharp/sonnetdb?label=iotsharp/sonnetdb&sort=semver)](https://hub.docker.com/r/iotsharp/sonnetdb)
[![Docker Pulls](https://img.shields.io/docker/pulls/iotsharp/sonnetdb?label=Docker%20Pulls)](https://hub.docker.com/r/iotsharp/sonnetdb)
[![GHCR Package](https://img.shields.io/badge/GHCR-ghcr.io%2Fiotsharp%2Fsonnetdb-2ea44f)](https://github.com/IoTSharp/SonnetDB/pkgs/container/sonnetdb)

### Connectors

[![C Connector](https://img.shields.io/badge/C-Connector-blue)](connectors/c/README.md)
[![Go Connector](https://img.shields.io/badge/Go-Connector-00ADD8)](connectors/go/README.md)
[![Rust Connector](https://img.shields.io/badge/Rust-Connector-DEA584)](connectors/rust/README.md)
[![Java Connector](https://img.shields.io/badge/Java-Connector-f89820)](connectors/java/README.md)
[![Python Connector](https://img.shields.io/badge/Python-Connector-3776AB)](connectors/python/README.md)
[![Connector Releases](https://img.shields.io/badge/Downloads-GitHub%20Releases-black)](https://github.com/IoTSharp/SonnetDB/releases)

## 🧱 What Is Included

| Component | Purpose |
| --- | --- |
| `src/SonnetDB.Core` | Multi-model core library: time-series, relational tables, KV, documents, search, object-storage adapter, local message queue, native property graph, backup/restore, and persistence. No third-party runtime dependencies |
| `src/SonnetDB` | HTTP server, first-run setup, auth/RBAC, SSE, MCP, Admin UI, Copilot bridge, binary-frame endpoints, MQTT broker/client, and bundled `/help` docs |
| `src/SonnetDB.Data` | ADO.NET provider; NuGet package ID `SonnetDB`, namespace `SonnetDB.Data` |
| `src/SonnetDB.EntityFrameworkCore` | EF Core provider with `UseSonnetDB(...)`, type mapping, query translation, and migrations SQL |
| `src/SonnetDB.Cli` | `sndb` CLI: local/remote connections, profile management, interactive REPL |
| `extensions/SonnetDB.Caching.EasyCaching` | EasyCaching provider backed by SonnetDB KV keyspaces |
| `extensions/SonnetDB.Caching.Distributed` | `IDistributedCache` provider backed by SonnetDB KV keyspaces |
| `web` | Admin frontend (SonnetDB Studio, global CopilotDock, published SPA assets) |
| `src/SonnetDB.Studio` | NativeWebHost-based SonnetDB Studio desktop shell |
| `extensions/sonnetdb-vscode` | [Official VS Code extension](https://marketplace.visualstudio.com/items?itemName=iotsharp.sonnetdb-vscode) for remote/managed-local connections, Explorer, SQL, result views, and Copilot |
| `docs` | JekyllNet documentation site source, bundled into the Docker image |

## 📚 Deep-Dive Docs

README keeps the product overview and shortest setup path. Detailed material lives in topic docs:

| Topic | Docs |
| --- | --- |
| Getting started, deployment, first-run setup | [Getting Started](docs/getting-started.md) |
| Time-series modeling and measurement / tag / field / time | [Data Model](docs/data-model.md) |
| SQL grammar, functions, control-plane SQL | [SQL Reference](docs/sql-reference.md), [SQL Cookbook](docs/sql-cookbook.md) |
| Web Admin, SQL Workbench, Copilot | [SonnetDB Workbench](docs/web-workbench.md) |
| Copilot providers, model groups, local models | [Copilot Provider and Model Catalog](docs/copilot-providers.md) |
| Nine-model workbenches and Web Admin / Studio / VS Code parity | [Management Tools and Three-Surface Matrix](docs/management-tools.md) |
| VS Code installation, connections, and extension development | [Install from Marketplace](https://marketplace.visualstudio.com/items?itemName=iotsharp.sonnetdb-vscode), [SonnetDB for VS Code](extensions/sonnetdb-vscode/README.md) |
| Embedded API, ADO.NET, EF Core, CLI | [Embedded API](docs/embedded-api.md), [ADO.NET](docs/ado-net.md), [CLI](docs/cli-reference.md) |
| Deterministic text chunks, full-snapshot diffs, and bounded RAG apply callbacks (Core building blocks) | [RAG Ingestion Core](docs/rag-ingestion-core.md) |
| Bulk ingest, Line Protocol, JSON ingest | [Bulk Ingest](docs/bulk-ingest.md) |
| KV, documents, full-text, vector, Hybrid Search | [KV Keyspace](docs/kv-keyspace.md), [Document Store](docs/document-store.md), [Document Quickstart](samples/SonnetDB.DocumentQuickstart/README.md), [MongoDB-like Migration](docs/mongodb-migration.md), [Vector Search](docs/vector-search.md) |
| Graph Beta native storage, SQL/PGQ, GQL-style reads, and GraphRAG contracts (production evidence gates incomplete) | [Graph GQL-style Entry](docs/m40-graph-364-gql-entry.md), [Knowledge Graph and GraphRAG Contract](docs/m40-graph-365-knowledge-contract.md), [Native Property Graph Roadmap and Boundaries](docs/native-graph-database-roadmap.md) |
| Binary frame protocol, MQTT ingest | [Frame Protocol](docs/frame-protocol.md) |
| Geospatial, trajectory, forecast, PID | [Geospatial](docs/geo-spatial.md), [Forecast](docs/forecast.md), [PID Control](docs/pid-control.md) |
| Architecture, file layout, backup/restore | [Architecture](docs/architecture.md), [File Format](docs/file-format.md), [Backup & Restore](docs/backup-restore.md) |
| Release artifacts, Docker, installers | [Release Docs](docs/releases/README.md) |
| Performance and reliability | [Benchmark README](tests/SonnetDB.Benchmarks/README.md), [Recent Performance & Reliability Updates](docs/performance-reliability-updates.md) |
| Historical delivery claims, evidence limits, and unfulfilled plans | [Changelog verification](docs/audits/changelog-verification-20260905.md), [Archived plans](docs/audits/historical-plans-from-changelog.md), [Future roadmap](ROADMAP.md) |

## 📊 Benchmarks And Reliability

Use [tests/SonnetDB.Benchmarks/README.md](tests/SonnetDB.Benchmarks/README.md) and each report's environment, commands, and raw samples to interpret benchmark results. **Existing reports include embedded tests and same-machine container comparisons; their results apply to their stated workloads and do not predict production performance.** The [nine-domain performance report](docs/benchmarks/system-performance-20260901.md) still marks fixed-hardware, ARM64, production-corpus, and seven-day mixed-workload evidence as `NOT_RUN`.

- Embedded write, range query, time-window aggregation, vector recall, and geospatial queries have dedicated benchmarks.
- Time-series WAL durability has three levels (in-process buffer / OS page cache / per-batch fsync). Segments use fsync before publication by default, and time-series Delete unconditionally syncs the WAL. Durability depends on configuration and the operating system and storage device honoring flushes; existing recovery tests do not promise zero loss under every power failure or media fault. See [Architecture](docs/architecture.md) and [Recent Performance & Reliability Updates](docs/performance-reliability-updates.md).

## 🤝 Parity vs Open-Source Stack

SonnetDB provides a parity suite comparing covered scenarios against PostgreSQL, MongoDB, InfluxDB, VictoriaMetrics, Redis, Qdrant, MinIO, NATS JetStream, Meilisearch, and ClickHouse. MongoDB is a Document semantics reference only; the suite does not claim wire protocol, BSON command, or official Driver connection compatibility. `.github/workflows/parity.yml` schedules the `light` / `full` matrix daily; capability, reliability, and algorithmic accuracy are gates, while performance numbers are warning/report only. A schedule, sample report, or passing subset does not establish a passing complete external stack or seven-day evidence window. See M20 in [ROADMAP.md](ROADMAP.md) for the recorded evidence status, [sample-run.md](tests/SonnetDB.Parity/reports/sample-run.md) for a readable example, and [the parity plan](docs/parity-roadmap.md) for scope.

## 🎯 Positioning & Boundaries

To avoid overselling, here is what SonnetDB is **not**, and where its current limits are:

- **Single-node engine**: it runs on a single node today. There is **no** built-in replication, high availability, automatic failover, or sharded clustering. Cross-node redundancy must be handled at the application or ops layer.
- **Multi-model is a combination, not "best at everything"**: putting several data models in one process is about reducing component count, not a claim to beat every specialized database on its own turf. For extreme time-series, vector, or relational performance, still evaluate the dedicated products.
- **SQL is a subset**: the dialect covers common queries, aggregation, joins, transactions, and multi-model extensions, but does not guarantee full SQL-standard compatibility.
- **Benchmarks are same-machine and rough**: the numbers in this README and the docs come from same-machine comparisons on a single dev box, used for relative reference and regression — they **do not** predict performance on your production hardware.

Within these boundaries, the goal is to make "one component for the common data needs" reliable, fast enough, and good enough.

C# / .NET is the core implementation and primary integration ecosystem. Embedded deployments, servers, industrial edge, device data, and AI applications are deployment options or use cases rather than the product category itself.

## 🧭 Design Principles

- Safe-only core: no `unsafe`, and no third-party runtime dependencies.
- A database directory holds the persisted data.
- Embedded and server modes share SQL / API semantics.
- Management capabilities are built into Server, Web Admin, CLI, and Copilot.
- AI capabilities serve data query, diagnostics, and operations through Copilot, MCP, and provider abstractions without binding SonnetDB to one model vendor.

## 💬 Community

Scan the QR code to join the SonnetDB WeCom (Enterprise WeChat) group for release updates, questions, and feedback:

<img src="docs/assets/qr-group.png" alt="SonnetDB WeCom group QR code" width="240" />

- File an issue / PR: [GitHub Issues](https://github.com/IoTSharp/SonnetDB/issues)
- Roadmap: [ROADMAP.md](ROADMAP.md)
- Environment qualification route: [roadmap-environment-validation.md](docs/roadmap-environment-validation.md)
- Changelog: [CHANGELOG.md](CHANGELOG.md)
- AI collaboration guide: [AGENTS.md](AGENTS.md)
- AI / Agent quick index: [llms.txt](llms.txt)
- Complete vendor-neutral model context: [llms-full.txt](llms-full.txt)
- External agents, MCP, and safety: [AI / Agent guide](docs/ai-agent-guide.md)

## 📄 License

[MIT](LICENSE)
