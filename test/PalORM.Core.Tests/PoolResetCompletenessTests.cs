using System.Reflection;
using System.Text.RegularExpressions;

namespace PalORM.Core.Tests;

/// <summary>加固 4（2026-10-13 池化全面审计）：池化归还复位清单的机械化守卫。
/// <para><b>防什么</b>：未来给 DataSession/SessionOperationState 新增可变实例字段而忘了
/// <c>DataSession.ReturnToPoolAsync</c> 的瞬态复位（或有意保留却未登记白名单）——租期 A 的
/// 状态串味到租期 B。人工纪律防不住跨月的新增字段，本守卫把"忘登记"变成测试失败。
/// 判定：非 static、非 readonly 的实例字段必须落在两张表之一——
/// <see cref="ResetOnReturn"/>（归还时复位：瞬态语义）或
/// <see cref="KeptAcrossRentals"/>（跨租期保留：槽/池标记/计数器等，含保留理由）。
/// readonly 字段免检（构造后不可变，无从串味）。</para>
/// <para><b>与 Reset 对账</b>：ResetOnReturn 集合与 ReturnToPoolAsync 的复位语句一一对应
///（新增复位字段时两处同步改；若测试红在这张表，说明实现漏写了复位语句）。</para></summary>
public sealed class PoolResetCompletenessTests
{
    /// <summary>归还时复位的瞬态字段（与 ReturnToPoolAsync 的赋值语句逐项对应）。
    /// _interceptors 是 readonly List（内容级复位，Clear+回填），字段本身免检。</summary>
    private static readonly HashSet<string> ResetOnReturn =
    [
        "_ignoreFilters", "_tenantId", "_tenantScopeEntry", "_isolationLevel",
        "_options", "_resilience", "_commandTimeoutSeconds",
        "_lastMigrationResult", "_rentDirtyMask", "_reusableCommandPromotions",
        // P2-8（2026-12-06）：两个 Last* 统一语义——都是「本会话最近一次迁移操作的产物」，
        // 归还时一起复位（原实现只清 Result，跳过清单跨租期残留）。
        "_lastMigrationSkippedIndexes",
    ];

    /// <summary>跨租期保留的字段（含理由）：
    /// _reusableInsert/Update/GetByKey/Delete/Upsert/SoftDelete 与 _querySlot（复用槽：池化的核心收益）；
    /// 六个 *_WriteOps/_getByKeyReadOps 计数器（晋升判据，保留使已晋升状态跨租期持续）；
    /// _parallelReadConnections/_idleParallelReadConnections（并行池，作用域退出即空，
    /// Park 门禁保证归还时无作用域）；_materializedCapacity（容量启发，租期无关近似）；
    /// _readConnection（会话级读连接，AcquireReadConnectionAsync 自带死连接重建）；
    /// _readConnProvider/_readConnReturner（W1 惰性读路由委托：绑定 this 的方法组，
    /// 幂等无状态，保留使第二租期起 From&lt;T&gt; 免重建）；
    /// _connectionStateMayBeDirty（原生 SQL 脏标记：租期内置位，
    /// 跨租期存活以触发下一次租出复位，PrepareForRentAsync 复位成功后清零）；
    /// _lastReturnedTimestamp（空闲探活时刻：归还时写 TickCount64，跨租期保留以判定空闲时长）；
    /// _pool/_poolBaseOptions/_poolBaseResilience（池标记与
    /// 复位基准，永不复位）；_poolBaseCommandInterceptors（S2 命令拦截器池基准，同上——
    /// 租期加项在 dirty 位置位时释放并复位回本基准）；
    /// ResilienceGeneration（单调代际，仅用于 builder 的弹性配置
    /// 快照判定；builder 不跨租期存活，代际无需随池基准复位）。</summary>
    private static readonly HashSet<string> KeptAcrossRentals =
    [
        "_reusableInsert", "_reusableUpdate", "_reusableGetByKey", "_reusableDelete",
        "_reusableUpsert", "_reusableSoftDelete",
        "_querySlot",
        "_insertWriteOps", "_updateWriteOps", "_getByKeyReadOps", "_deleteWriteOps",
        "_upsertWriteOps", "_softDeleteWriteOps",
        "_parallelReadConnections", "_idleParallelReadConnections",
        "_readConnection",
        "_readConnProvider", "_readConnReturner",
        "_connectionStateMayBeDirty",
        // 连接判死标记（FLT-4，2026-11-04）：命中 IsConnectionFailure 后置位，
        // 下次建命令前重建连接后清零；跨租期存活是刻意的——物理连接跨租期复用，
        // 判死标记必须活到下一次建命令才能触发重建
        "_connectionPoisoned",
        // _conn（FLT-4，2026-11-04 起非 readonly）：连接判死后整体替换，
        // 新连接跨租期保留；旧连接在替换时释放；_ownsConnection 随重建接管新连接所有权（C7）
        "_conn", "_ownsConnection", "_rebuildingAsync",
        "_lastReturnedTimestamp",
        // F10（2026-12-04）：异步重建单飞完成信号——只在重建进行中非 null，重建 finally
        // 即置 null；Park 前置校验保证归还时无活动操作（重建是操作内行为），故恒 null。
        "_rebuildCompletion",
        // F08（2026-12-09）：编译计划清册——跨租期保留（计划对象归调用方，池化归还不清；
        // 命令按连接引用一致性自行重建）。会话真实释放时经 DisposeLeakedCompiledQueriesAsync 清理。
        "_compiledQueries",
        "_pool", "_poolBaseOptions", "_poolBaseInterceptors", "_poolBaseCommandInterceptors", "_poolBaseResilience",
        "ResilienceGeneration",
        // Q11（2026-12-12）：连接串指纹缓存作用域键——由 _conn 的连接串派生，与 _conn 同生命周期
        //（判死重建/替换连接时 RefreshConnectionScopeKey 刷新）；连接跨租期保留故一并保留。
        "_connectionScopeKey",
        // Q4（2026-12-15）：租期代际——单调递增、每次租出 +1（PrepareForRentAsync），
        // 刻意不随归还复位（复位会让旧租期 builder 与新租期相等，破坏跨租期判定）。
        "_rentEpoch",
    ];

    /// <summary>SessionOperationState 可变字段的跨租期归属全集（按复位机制分组，全部显式登记）：
    /// Park 收口复位：_transaction/_transactionOperationOwner/_externalTransaction/_state（驻留置 3）；
    /// Exit/事务流退出路径归零（Park 前置校验保证这些能量在驻留时点恒为零——非零即抛，不可能带残留进池）：
    /// _isActive/_activeOperation/_activeOperationOwner/_activeTransaction/_transactionOwner/
    /// _transactionResources/_transactionCompleting/_parallelReadScopes/_activeReadLeases/_readLeasesDrained；
    /// 归还复位（DataSession.ReturnToPoolAsync）：DefersPostCommitActions/_postCommitBackfills（Discard）；
    /// 无锁门禁镜像：_fastState（Exit 锁内归零；Park 前置校验保证驻留时无活动操作）、
    /// _disposing（Park 置 1 / Unpark 复位 0，终态保持 1）、_prewarmed（Unpark 复位 false，
    /// 使新租期在另一异步流上重新预热）；
    /// 生命周期终态：_disposeTask（仅真实释放路径产生，驻留会话恒 null）；
    /// 跨租期保留：CompletedOps（原 OwnerPrewarmed，深挖轮改计数——AsyncLocal 槽值随异步流
    /// 不跨租期，保留计数使第二租期起免 EC 拷贝且立即达预热门槛）、
    /// DisposeWaitTimeout（测试注入的实例配置，与租期无关）。</summary>
    private static readonly HashSet<string> OperationStateClassified =
    [
        // Park 收口复位
        "_transaction", "_transactionOperationOwner", "_externalTransaction",
        // Exit/事务流退出归零（Park 前置校验兜底）
        "_activeOperation", "_activeOperationOwner", "_activeTransaction",
        "_transactionOwner", "_transactionResources", "_transactionCompleting",
        "_readLeasesDrained",
        // 归还复位（ReturnToPoolAsync）
        // T1（2026-12-15）：_transactionScope 由事务流退出/局部作用域退出清零；驻留时点
        // 事务流与活动操作均被 Park 前置校验拒绝，故不可能带残留进池
        "_transactionScope",
        // C6/OPT-2 单字原子门禁状态机与预热标志（Park/Unpark/Exit 收口）
        "_packedState", "_prewarmed",
        // 生命周期终态
        "_disposeTask", "_fastDisposeRunning", "_fastDisposeReady",
        // 跨租期保留
        "CompletedOps", "DisposeWaitTimeout",
        // 跨租期保留（M4.6：物化容量启发是"上次行数"近似量，不随租期复位；
        // 2026-11-01 惰性晋升的内联单槽与字典同源，保留理由相同且行数有 4096 上界）
        "_materializedCapacity", "_materializedType", "_materializedCount",
    ];

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S3011",
        Justification = "守卫测试只读取私有字段名做白名单对账（防池化复位遗漏），不读写字段值、不绕过任何不变式。")]
    [Test]
    public async Task DataSession_MutableFields_AreAllClassifiedForPoolReturn()
    {
        string[] unclassified = [.. typeof(DataSession<PalORM.Sqlite.SqliteProvider>)
            .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(static f => !f.IsInitOnly && !f.IsLiteral)
            .Select(static f => f.Name)
            .Where(name => !ResetOnReturn.Contains(name) && !KeptAcrossRentals.Contains(name))];

        await Assert.That(string.Join(", ", unclassified))
            .IsEmpty()
            .Because("DataSession 新增可变字段必须归入池化归还两表之一（并同步 ReturnToPoolAsync 或登记保留理由）："
                + "归 ResetOnReturn 的必须写复位语句；归 KeptAcrossRentals 的必须在注释里给保留理由。"
                + "未分类字段 = 租期串味漏洞。");
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "S3011",
        Justification = "守卫测试只读取私有字段名做白名单对账（防池化复位遗漏），不读写字段值、不绕过任何不变式。")]
    [Test]
    public async Task SessionOperationState_MutableFields_AreAllClassifiedForPoolReturn()
    {
        // 属性 backing field（<X>k__BackingField）归一为属性名后对账
        string[] unclassified = [.. typeof(SessionOperationState)
            .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(static f => !f.IsInitOnly && !f.IsLiteral)
            .Select(static f => f.Name.EndsWith(">k__BackingField", StringComparison.Ordinal)
                ? f.Name[1..^">k__BackingField".Length]
                : f.Name)
            .Where(name => !OperationStateClassified.Contains(name))];

        await Assert.That(string.Join(", ", unclassified))
            .IsEmpty()
            .Because("SessionOperationState 新增可变字段必须显式登记 OperationStateClassified"
                + "（注释里写清复位机制：Park 收口/退出路径归零/归还复位/终态/保留）——"
                + "否则驻留态残留会进入下一租期。");
    }

    [Test]
    public async Task ResetOnReturn_MatchesReturnToPoolImplementation()
    {
        // 对账第二面：ResetOnReturn 表里的每个字段，ReturnToPoolAsync 源码里必须有对应复位语句
        // （防"表里登记了、实现忘写"的假绿）。读源码文件做文本级核对——比反射拿方法体可靠。
        // 2026-11-03 修复：原实现在**整个 DataSession.cs 全文**里找 `${name} = `，
        // 而 ResetOnReturn 的 8 个字段在别处也有赋值（_tenantId 在 WithTenant、_options 在
        // 构造函数与 UpdateResilience 等），把 ReturnToPoolAsync 里的复位语句删掉仍绿。
        // 现在先截出 ReturnToPoolAsync 的方法体，只在方法体内核对。
        string sourcePath = FindSourceFile("DataSession.cs");
        string source = await File.ReadAllTextAsync(sourcePath).ConfigureAwait(false);

        string methodBody = ExtractMethodBody(source, "ReturnToPoolAsync");
        await Assert.That(methodBody.Length)
            .IsGreaterThan(0)
            .Because("未截出 ReturnToPoolAsync 方法体——方法名或文件结构已变，本对账需要重锚");

        string[] missing = [.. ResetOnReturn
            .Where(name => !methodBody.Contains($"Volatile.Write(ref {name}", StringComparison.Ordinal)
                && !methodBody.Contains($"{name} = ", StringComparison.Ordinal))];
        await Assert.That(string.Join(", ", missing))
            .IsEmpty()
            .Because("ResetOnReturn 表中的字段在 ReturnToPoolAsync 里没有复位语句——表与实现漂移。");
    }

    /// <summary>从源码文本截出指定方法的方法体（按大括号配平）。
    /// <para>方法签名可能跨行（async ValueTask&lt;bool&gt; ReturnToPoolAsync(\n DataSession&lt;TProvider&gt; session, ...)），
    /// 因此先定位签名所在行，再从其后第一个 <c>{</c> 开始配平到对应 <c>}</c>。</para>
    /// <para><b>不能用 <c>IndexOf(methodName)</c> 定位</b>：方法名在注释里也会出现
    /// （DataSession.cs:758 的注释就提到 ReturnToPoolAsync），从注释位置起截会把注释后面的
    /// 任意代码块当方法体，导致全部字段误判缺失（2026-11-03 实测踩到）。
    /// 改为匹配"访问修饰符 + ... + 方法名 + 左括号"的签名形态。</para></summary>
    private static string ExtractMethodBody(string source, string methodName)
    {
        // 签名形态：private/internal/public/protected ... ReturnToPoolAsync(
        Match signature = Regex.Match(
            source,
            $@"(?:private|internal|public|protected)[^\n]*\b{Regex.Escape(methodName)}\s*\(",
            RegexOptions.CultureInvariant);
        if (!signature.Success) return string.Empty;

        int openBrace = source.IndexOf('{', signature.Index);
        if (openBrace < 0) return string.Empty;

        int depth = 0;
        for (int i = openBrace; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0) return source[openBrace..(i + 1)];
            }
        }
        return string.Empty;
    }

    private static string FindSourceFile(string fileName)
    {
        // 测试程序集工作目录向上回溯找 src 源码（仓库布局固定 src/PalORM.Core/*.cs）
        string? directory = AppContext.BaseDirectory;
        while (directory is not null && !File.Exists(Path.Combine(directory, "src", "PalORM.Core", fileName)))
            directory = Path.GetDirectoryName(directory);
        return directory is null
            ? throw new InvalidOperationException($"未找到 src/PalORM.Core/{fileName}（从 {AppContext.BaseDirectory} 回溯）")
            : Path.Combine(directory, "src", "PalORM.Core", fileName);
    }
}
