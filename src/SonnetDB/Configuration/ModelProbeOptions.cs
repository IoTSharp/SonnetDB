namespace SonnetDB.Configuration;

/// <summary>定时只读模型探针的服务端配置。</summary>
public sealed class ModelProbeOptions
{
    /// <summary>启用后台探测与指标导出。默认关闭。</summary>
    public bool Enabled { get; set; }

    /// <summary>前一轮完成后的间隔，范围 10～3600 秒。</summary>
    public int IntervalSeconds { get; set; } = 60;

    /// <summary>单项探测时限，范围 50～5000 毫秒。</summary>
    public int TimeoutMilliseconds { get; set; } = 1000;

    /// <summary>最多八个数据库，每个数据库可配置八种模型的固定目标。</summary>
    public ModelProbeDatabaseOptions[] Databases { get; set; } = [];

    /// <summary>实例级 SonnetMQ 探针的 topic。</summary>
    public string? MqTopic { get; set; }
}

/// <summary>一个数据库上的固定只读探测目标。</summary>
public sealed class ModelProbeDatabaseOptions
{
    /// <summary>已注册的数据库名。</summary>
    public string Database { get; set; } = "";

    /// <summary>时序探针的目标序列 ID。</summary>
    public ulong? TimeSeriesId { get; set; }

    /// <summary>时序探针的目标字段。</summary>
    public string? TimeSeriesField { get; set; }

    /// <summary>默认 schema 下的目标关系表。</summary>
    public string? Table { get; set; }

    /// <summary>目标关系表的单列 Int64 主键值。</summary>
    public long? TableKey { get; set; }

    /// <summary>目标 KV keyspace。</summary>
    public string? KvKeyspace { get; set; }

    /// <summary>目标 KV 键。</summary>
    public string? KvKey { get; set; }

    /// <summary>目标 JSON 文档集合。</summary>
    public string? DocumentCollection { get; set; }

    /// <summary>目标 JSON 文档 ID。</summary>
    public string? DocumentId { get; set; }

    /// <summary>包含目标全文索引的文档集合。</summary>
    public string? FullTextCollection { get; set; }

    /// <summary>目标全文索引。</summary>
    public string? FullTextIndex { get; set; }

    /// <summary>包含目标向量索引的文档集合。</summary>
    public string? VectorCollection { get; set; }

    /// <summary>目标向量索引。</summary>
    public string? VectorIndex { get; set; }

    /// <summary>目标对象的桶名。</summary>
    public string? ObjectBucket { get; set; }

    /// <summary>目标对象的键。</summary>
    public string? ObjectKey { get; set; }

    /// <summary>目标原生属性图。</summary>
    public string? Graph { get; set; }

    /// <summary>目标图顶点 ID。</summary>
    public long? GraphVertexId { get; set; }
}
