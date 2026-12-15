namespace Search.Infrastructure.Indexing;

public sealed class ElasticsearchOptions
{
    public const string Section = "Elasticsearch";

    /// <summary>For example <c>http://elasticsearch:9200</c>. Required.</summary>
    public string Url { get; set; } = string.Empty;

    public int RequestTimeoutSeconds { get; set; } = 10;

    /// <summary>
    /// How long Elasticsearch remembers the version of a deleted document (<c>index.gc_deletes</c>, default 60s). It must outlast a
    /// late redelivery (the retry topic waits 1 minute), or an old upsert brings a deleted product back. Applied when the index is created.
    /// </summary>
    public int DeleteRetentionMinutes { get; set; } = 24 * 60;

    /// <summary>Wait between bootstrap attempts while Elasticsearch is not reachable.</summary>
    public int BootstrapRetrySeconds { get; set; } = 5;

    /// <summary>How often the alias is verified once it exists, so a wiped cluster is set up again.</summary>
    public int BootstrapCheckSeconds { get; set; } = 30;
}
