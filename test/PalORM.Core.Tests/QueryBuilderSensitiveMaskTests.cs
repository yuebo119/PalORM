using PalORM.Sqlite;

// PALORM059 文件级豁免：本文件验证掩码字典的写时复制——故意丢弃 Set 返回值并断言
// root/fork 的掩码互不污染。规则命中是预期行为；豁免不扩散到其他文件。
#pragma warning disable PALORM059

namespace PalORM.Core.Tests;

/// <summary>
/// S-09（2026-12-03）：<see cref="QueryBuilder{T}"/> 的敏感列掩码字典写时复制。
/// <para><b>缺陷形态</b>：builder 是 struct，<c>QueryBuilder&lt;T&gt; fork = root;</c> 是值拷贝，
/// 但引用类型字段（掩码字典）仍共享同一实例。修复前 <c>Set</c> 用
/// <c>(_sensitiveMasks ??= new ...)[name] = mask</c> 就地写共享字典——分叉后任一分支的敏感列
/// 登记都会泄漏进另一分支的执行快照（掩码条目多出不属于本 builder 的参数）。</para>
/// <para>本测试直接驱动分叉路径，不执行 SQL：断言两实例字典引用不同、条目集合互不包含
/// 对方的后续写入。</para>
/// </summary>
internal sealed class QueryBuilderSensitiveMaskTests
{
    [Test]
    public async Task StructFork_WritesAreIsolated_ByCopyOnWrite()
    {
        await using DataSession<SqliteProvider> session =
            await DataSession<SqliteProvider>.CreateAsync(
                new DbOptions { ConnectionString = "Data Source=:memory:" });

        QueryBuilder<MaskingE2EEntity> root = session.From<MaskingE2EEntity>();
        root.Set(static entity => entity.SensitiveValue, "first");
        // struct 值拷贝：修复前 fork 与 root 共享同一掩码字典。
        QueryBuilder<MaskingE2EEntity> fork = root;
        fork.Set(static entity => entity.SensitiveValue, "second");

        await Assert.That(root._sensitiveMasks).IsNotNull();
        await Assert.That(fork._sensitiveMasks).IsNotNull();
        await Assert.That(ReferenceEquals(root._sensitiveMasks, fork._sensitiveMasks)).IsFalse()
            .Because("分叉后的两次登记必须落在不同字典实例（写时复制）");

        // 根 builder 只有自己的 1 条登记；fork 的第二次 Set 不得回流到 root。
        await Assert.That(root._sensitiveMasks!.Count).IsEqualTo(1);
        await Assert.That(fork._sensitiveMasks!.Count).IsEqualTo(2);

        string forkOnlyKey = fork._sensitiveMasks!.Keys
            .Single(static key => !string.Equals(key, "@p0", StringComparison.Ordinal));
        await Assert.That(root._sensitiveMasks!.ContainsKey(forkOnlyKey)).IsFalse()
            .Because("fork 后续登记的参数不得出现在 root 的掩码集合中");
        // 两处登记的都是同一列 → 掩码相同（注册表值），证明 fork 侧条目内容完好。
        await Assert.That(fork._sensitiveMasks[forkOnlyKey])
            .IsEqualTo(root._sensitiveMasks.Values.Single());
    }
}
