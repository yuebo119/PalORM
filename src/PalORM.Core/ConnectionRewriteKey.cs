namespace PalORM;

/// <summary>F-01（2026-12-20 全量审计）：连接串改写缓存的 Provider 维度。
/// 键里显式携带 Provider 而不是依赖各 Provider 的私有静态字典隔离——两个 Provider 的
/// 键类型相同，Provider 维度必须参与相等性（日志去重与跨 Provider 键测试依赖它）。</summary>
internal enum ConnectionRewriteProvider : byte
{
    /// <summary>MySQL（MySqlConnector 适配）。</summary>
    MySql = 1,

    /// <summary>PostgreSQL（Npgsql 适配）。</summary>
    PostgreSql = 2,
}

/// <summary>F-01：<see cref="ConnectionStringTuning"/> 全部旋钮的不可变值快照。
/// <para><b>为什么需要快照</b>：改写缓存键曾按「常见输入」手工列字段，调优旋钮增加后键没有
/// 同步扩展，导致同连接串跨配置串值。本快照逐字段保存可空值，<c>null</c>（走推荐策略）与
/// 显式 <c>false</c> / <c>0</c> 由 <c>int?</c>/<c>bool?</c> 的默认相等语义天然区分。</para>
/// <para><b>维护契约</b>：<see cref="ConnectionStringTuning"/> 新增属性时必须同步本类型；
/// <c>ConnectionStringTuningTests.ConnectionRewriteKey_ContainsEveryConnectionStringTuningField</c>
/// 以反射逐属性核对，漏加即红。禁止把 <see cref="ConnectionStringTuning"/> 对象引用放进键。</para></summary>
internal readonly record struct ConnectionStringTuningSnapshot
{
    public int? MaxPoolSize { get; init; }
    public int? MinPoolSize { get; init; }
    public int? PoolIdleTimeoutSeconds { get; init; }
    public int? PoolLifetimeMinutes { get; init; }
    public int? PrepareCacheSize { get; init; }
    public int? PrepareThreshold { get; init; }
    public int? BufferSize { get; init; }
    public int? CancellationTimeoutSeconds { get; init; }
    public bool? AutoEnlist { get; init; }
    public bool? ConnectionReset { get; init; }
    public bool? AllowLoadLocalInfile { get; init; }
    public bool? NoResetOnClose { get; init; }
    public bool? Enlist { get; init; }
    public bool? ServerRedirectionPreferred { get; init; }

    /// <summary>从配置对象复制全部旋钮值；<paramref name="tuning"/> 为 null 时返回全 null 快照
    ///（与「每个旋钮都未表态」等价，推荐策略据此生效）。</summary>
    public static ConnectionStringTuningSnapshot From(ConnectionStringTuning? tuning)
        => tuning is null
            ? default
            : new ConnectionStringTuningSnapshot
            {
                MaxPoolSize = tuning.MaxPoolSize,
                MinPoolSize = tuning.MinPoolSize,
                PoolIdleTimeoutSeconds = tuning.PoolIdleTimeoutSeconds,
                PoolLifetimeMinutes = tuning.PoolLifetimeMinutes,
                PrepareCacheSize = tuning.PrepareCacheSize,
                PrepareThreshold = tuning.PrepareThreshold,
                BufferSize = tuning.BufferSize,
                CancellationTimeoutSeconds = tuning.CancellationTimeoutSeconds,
                AutoEnlist = tuning.AutoEnlist,
                ConnectionReset = tuning.ConnectionReset,
                AllowLoadLocalInfile = tuning.AllowLoadLocalInfile,
                NoResetOnClose = tuning.NoResetOnClose,
                Enlist = tuning.Enlist,
                ServerRedirectionPreferred = tuning.ServerRedirectionPreferred,
            };
}

/// <summary>F-01（2026-12-20 全量审计缺陷）：连接串改写缓存的完整输入快照键。
/// <para><b>为什么是强类型值键</b>：旧实现用匿名 tuple 手工列 5~7 个字段，改写函数后来增加的
/// <see cref="ConnectionStringTuning"/> 旋钮没有同步进键——同连接串先后使用不同调优配置时，
/// 后一次复用前一次的改写结果（MySQL 11→11、PG 24576→24576 已实测复现）。本类型把
/// 「连接串指纹 + Provider 维度 + 策略版本 + 全部池/预编译默认旋钮 + 调优全字段快照」
/// 收进一个值语义 record struct，键完整性由测试逐属性锁定。</para>
/// <para><b>敏感数据</b>：指纹不可逆，旋钮都是非敏感数值/布尔值；连接串原文不进入键
///（连接串凭据只经指纹参与相等性）。</para></summary>
internal readonly record struct ConnectionRewriteKey
{
    /// <summary>改写策略版本——改写规则发生语义变化时递增，使旧缓存条目自然失配。</summary>
    public const int CurrentStrategyVersion = 1;

    /// <summary>连接串的 64 位指纹（<see cref="ConnectionStringFingerprint.Compute"/>）。</summary>
    public ulong Fingerprint { get; init; }

    /// <summary>Provider 维度（方言/驱动改写规则不同）。</summary>
    public ConnectionRewriteProvider Provider { get; init; }

    /// <summary>改写策略版本（见 <see cref="CurrentStrategyVersion"/>）。</summary>
    public int StrategyVersion { get; init; }

    /// <summary>连接池上限（<see cref="DbOptions.MaxPoolSize"/>）。</summary>
    public int MaxPoolSize { get; init; }

    /// <summary>连接池空闲保留下限（<see cref="DbOptions.MinPoolSize"/>）。</summary>
    public int MinPoolSize { get; init; }

    /// <summary>连接池空闲超时秒数（<see cref="DbOptions.PoolIdleTimeoutSeconds"/>）。</summary>
    public int PoolIdleTimeoutSeconds { get; init; }

    /// <summary>连接最大生命周期分钟数（<see cref="DbOptions.PoolLifetimeMinutes"/>）。</summary>
    public int PoolLifetimeMinutes { get; init; }

    /// <summary>PG 自动预编译缓存容量（<see cref="DbOptions.PrepareCacheSize"/>）。</summary>
    public int PrepareCacheSize { get; init; }

    /// <summary>PG 自动预编译使用次数门槛（<see cref="DbOptions.PrepareThreshold"/>）。</summary>
    public int PrepareThreshold { get; init; }

    /// <summary>显式调优旋钮的完整值快照（含 null 状态）。</summary>
    public ConnectionStringTuningSnapshot Tuning { get; init; }

    /// <summary>从连接串与配置构造完整键。每次建连一次，纯值拷贝，无分配。</summary>
    public static ConnectionRewriteKey Create(
        ConnectionRewriteProvider provider, string connectionString, DbOptions options)
        => new()
        {
            Fingerprint = ConnectionStringFingerprint.Compute(connectionString),
            Provider = provider,
            StrategyVersion = CurrentStrategyVersion,
            MaxPoolSize = options.MaxPoolSize,
            MinPoolSize = options.MinPoolSize,
            PoolIdleTimeoutSeconds = options.PoolIdleTimeoutSeconds,
            PoolLifetimeMinutes = options.PoolLifetimeMinutes,
            PrepareCacheSize = options.PrepareCacheSize,
            PrepareThreshold = options.PrepareThreshold,
            Tuning = ConnectionStringTuningSnapshot.From(options.ConnectionStringTuning),
        };
}
