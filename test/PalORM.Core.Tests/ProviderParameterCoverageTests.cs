using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using Npgsql;
using PalORM.MySql;
using PalORM.PostgreSql;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>T1-diff 补测（2026-12-07）：PostgreSQL 零装箱强类型参数的<b>DateTime 归一分支</b>
/// 与 MySQL 复位/瞬态判定的守卫分支。
/// <para><b>缺口来源</b>：<c>CreateTypedParameter&lt;T&gt;</c>/<c>SetParameterValue&lt;T&gt;</c>
/// 的 <c>typeof(T) == typeof(DateTime)</c>、<c>DateTime?</c>、null 与「参数是裸 DbParameter」
/// 四条分支只有常规值类型用例覆盖；<c>ResetConnectionStateAsync</c> 的非 MySQL 连接与
/// 无超时门控（timeout ≤ 0）两个前置 return 也从未执行。</para>
/// <para><b>断言什么</b>：归一后的 TypedValue 是 UTC（PG 对 timestamp 的既有契约），
/// 不是「参数创建成功」这种恒真断言；守卫分支断言不抛且保持原样。</para></summary>
public sealed class ProviderParameterCoverageTests
{
    /// <summary>DateTime 参数：本地时间被归一为 UTC（Kind=Utc）。</summary>
    [Test]
    public async Task PgCreateTypedParameter_DateTime_NormalizesToUtc()
    {
        var local = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Local);

        DbParameter parameter = PostgreSqlProvider.CreateTypedParameter("p", local)!;

        var typed = (NpgsqlParameter<DateTime>)parameter;
        await Assert.That(typed.TypedValue.Kind).IsEqualTo(DateTimeKind.Utc);
        await Assert.That(typed.TypedValue).IsEqualTo(local.ToUniversalTime());
    }

    /// <summary>DateTime? 参数：有值走归一，null 写 TypedValue = null。
    /// D03（2026-12-09）：null 不再构造非泛型 DBNull 参数——NpgsqlParameter&lt;T&gt; 接受 null
    /// 但拒绝 DBNull；泛型类型与 T 一致也是 SetParameterValue 类型判断的前提。</summary>
    [Test]
    public async Task PgCreateTypedParameter_NullableDateTime_HandlesBothBranches()
    {
        DateTime? hasValue = new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc);
        DbParameter withValue = PostgreSqlProvider.CreateTypedParameter("p", hasValue)!;
        var typedWithValue = (NpgsqlParameter<DateTime?>)withValue;
        await Assert.That(typedWithValue.TypedValue).IsEqualTo(hasValue);

        DateTime? noValue = null;
        DbParameter withNull = PostgreSqlProvider.CreateTypedParameter("p", noValue)!;
        var typedWithNull = (NpgsqlParameter<DateTime?>)withNull;
        await Assert.That(typedWithNull.TypedValue).IsNull();
    }

    /// <summary>引用类型 null：NpgsqlParameter&lt;T&gt; 且 TypedValue = null；普通值：NpgsqlParameter&lt;T&gt;。
    /// D03（2026-12-09）：null 不再落 DBNull（驱动拒绝）——所有分支返回与 T 匹配的泛型参数。</summary>
    [Test]
    public async Task PgCreateTypedParameter_NullAndPlainValue_MapAsDocumented()
    {
        string? nullString = null;
        DbParameter nullParam = PostgreSqlProvider.CreateTypedParameter("p", nullString)!;
        var typedNull = (NpgsqlParameter<string>)nullParam;
        await Assert.That(typedNull.TypedValue).IsNull();

        DbParameter intParam = PostgreSqlProvider.CreateTypedParameter("p", 7L)!;
        await Assert.That(intParam).IsAssignableTo<NpgsqlParameter<long>>();
        await Assert.That(((NpgsqlParameter<long>)intParam).TypedValue).IsEqualTo(7L);
    }

    /// <summary>就地更新：DateTime 走归一（目标为强类型参数时写 TypedValue，裸参数写 Value）；
    /// 普通值写 TypedValue；null 写 DBNull。</summary>
    [Test]
    public async Task PgSetParameterValue_AllBranches_UpdateAsDocumented()
    {
        var local = new DateTime(2026, 12, 7, 6, 0, 0, DateTimeKind.Local);
        var typed = new NpgsqlParameter<DateTime>("p", DateTime.UtcNow);
        PostgreSqlProvider.SetParameterValue(typed, local);
        await Assert.That(typed.TypedValue).IsEqualTo(local.ToUniversalTime());

        // 裸 DbParameter（非强类型）：写 Value
        var plain = new NpgsqlParameter("p", DBNull.Value);
        PostgreSqlProvider.SetParameterValue(plain, local);
        await Assert.That((DateTime)plain.Value!).IsEqualTo(local.ToUniversalTime());

        var typedLong = new NpgsqlParameter<long>("p", 0L);
        PostgreSqlProvider.SetParameterValue(typedLong, 9L);
        await Assert.That(typedLong.TypedValue).IsEqualTo(9L);

        var nullTarget = new NpgsqlParameter("p", 1L);
        PostgreSqlProvider.SetParameterValue<string>(nullTarget, null!);
        await Assert.That(nullTarget.Value).IsEqualTo(DBNull.Value);
    }

    /// <summary>F02（2026-12-25）：泛型强类型参数先写非 null 再写 null 不得抛
    /// InvalidCastException——null 经 TypedValue 写 default 映射 SQL NULL（Value setter 收
    /// DBNull 会强转失败）；DateTime? 有值仍归一 UTC。</summary>
    [Test]
    public async Task PgSetParameterValue_GenericTypedParameterNull_DoesNotThrowAndSetsSqlNull()
    {
        var typedString = new NpgsqlParameter<string>("s", "first");
        PostgreSqlProvider.SetParameterValue(typedString, "first");
        PostgreSqlProvider.SetParameterValue<string?>(typedString, null);
        await Assert.That(typedString.TypedValue).IsNull();
        PostgreSqlProvider.SetParameterValue(typedString, "second");
        await Assert.That(typedString.TypedValue).IsEqualTo("second");

        var local = new DateTime(2026, 12, 25, 8, 0, 0, DateTimeKind.Local);
        var typedNullableDate = new NpgsqlParameter<DateTime?>("d", local);
        PostgreSqlProvider.SetParameterValue(typedNullableDate, (DateTime?)local);
        await Assert.That(typedNullableDate.TypedValue!.Value.Kind).IsEqualTo(DateTimeKind.Utc);
        PostgreSqlProvider.SetParameterValue<DateTime?>(typedNullableDate, null);
        await Assert.That(typedNullableDate.TypedValue).IsNull();
        PostgreSqlProvider.SetParameterValue(typedNullableDate, (DateTime?)local);
        await Assert.That(typedNullableDate.TypedValue!.Value.Kind).IsEqualTo(DateTimeKind.Utc);

        var someGuid = Guid.NewGuid();
        var typedGuid = new NpgsqlParameter<Guid?>("g", someGuid);
        PostgreSqlProvider.SetParameterValue(typedGuid, (Guid?)someGuid);
        PostgreSqlProvider.SetParameterValue<Guid?>(typedGuid, null);
        await Assert.That(typedGuid.TypedValue).IsNull();
        PostgreSqlProvider.SetParameterValue(typedGuid, (Guid?)someGuid);
        await Assert.That(typedGuid.TypedValue).IsEqualTo(someGuid);

        var typedLong = new NpgsqlParameter<long?>("l", 7L);
        PostgreSqlProvider.SetParameterValue(typedLong, (long?)7L);
        PostgreSqlProvider.SetParameterValue<long?>(typedLong, null);
        await Assert.That(typedLong.TypedValue).IsNull();
        PostgreSqlProvider.SetParameterValue(typedLong, (long?)9L);
        await Assert.That(typedLong.TypedValue).IsEqualTo(9L);
    }

    /// <summary>P02（2026-12-25）：PG 参数归一按精确泛型类型分支读写 TypedValue——DateTime 变体
    /// 归一正确，无关泛型类型不读 .Value（20K 混合泛型参数 0 分配）。</summary>
    [Test]
    public async Task PgNormalizeCommandParameters_TypedDateTimeVariants_NormalizesUtcWithoutAllocation()
    {
        var local = new DateTime(2026, 12, 25, 8, 0, 0, DateTimeKind.Local);
        var utc = new DateTime(2026, 12, 25, 8, 0, 0, DateTimeKind.Utc);
        using var cmd = new NpgsqlCommand();
        var pDateTime = new NpgsqlParameter<DateTime>("dt", local);
        var pNullable = new NpgsqlParameter<DateTime?>("ndt", local);
        var pNullNullable = new NpgsqlParameter<DateTime?>("nndt", (DateTime?)null);
        var pDateTimeArray = new NpgsqlParameter<DateTime[]>("dta", [local, utc]);
        var pNullableArray = new NpgsqlParameter<DateTime?[]>("ndta", [local, null]);
        var pPlain = new NpgsqlParameter("plain", local);
        var pInt = new NpgsqlParameter<int>("i", 7);
        var pString = new NpgsqlParameter<string>("s", "x");
        cmd.Parameters.Add(pDateTime);
        cmd.Parameters.Add(pNullable);
        cmd.Parameters.Add(pNullNullable);
        cmd.Parameters.Add(pDateTimeArray);
        cmd.Parameters.Add(pNullableArray);
        cmd.Parameters.Add(pPlain);
        cmd.Parameters.Add(pInt);
        cmd.Parameters.Add(pString);

        PostgreSqlProvider.NormalizeCommandParameters(cmd);

        await Assert.That(pDateTime.TypedValue.Kind).IsEqualTo(DateTimeKind.Utc);
        await Assert.That(pNullable.TypedValue!.Value.Kind).IsEqualTo(DateTimeKind.Utc);
        await Assert.That(pNullNullable.TypedValue).IsNull();
        await Assert.That(pDateTimeArray.TypedValue!.All(static v => v.Kind == DateTimeKind.Utc)).IsTrue();
        await Assert.That(pNullableArray.TypedValue![0]!.Value.Kind).IsEqualTo(DateTimeKind.Utc);
        await Assert.That(pNullableArray.TypedValue![1]).IsNull();
        await Assert.That(((DateTime)pPlain.Value!).Kind).IsEqualTo(DateTimeKind.Utc);
        await Assert.That(pInt.TypedValue).IsEqualTo(7);
        await Assert.That(pString.TypedValue).IsEqualTo("x");

        await Assert.That(MeasureNormalizeAllocations()).IsEqualTo(0L)
            .Because("P02：泛型参数归一不得读 .Value（会装箱 TypedValue），循环 1000 次分配增量必须为 0");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long MeasureNormalizeAllocations()
    {
        var utc = new DateTime(2026, 12, 25, 8, 0, 0, DateTimeKind.Utc);
        using var cmd = new NpgsqlCommand();
        cmd.Parameters.Add(new NpgsqlParameter<DateTime>("dt", utc));
        cmd.Parameters.Add(new NpgsqlParameter<string>("s", "x"));
        cmd.Parameters.Add(new NpgsqlParameter<int>("i", 7));
        cmd.Parameters.Add(new NpgsqlParameter<DateTime?>("ndt", (DateTime?)utc));
        cmd.Parameters.Add(new NpgsqlParameter<int[]>("arr", [1, 2, 3]));
        cmd.Parameters.Add(new NpgsqlParameter("plain", utc));
        PostgreSqlProvider.NormalizeCommandParameters(cmd); // 预热（JIT/首调缓存）
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
            PostgreSqlProvider.NormalizeCommandParameters(cmd);
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    /// <summary>参数复制：Npgsql 对保 NpgsqlDbType；非 Npgsql 源退 DbType；值恒复制。</summary>
    [Test]
    public async Task PgCopyParameterValue_NpgsqlAndPlainSources_MapAsDocumented()
    {
        var source = new NpgsqlParameter { ParameterName = "p", Value = 1L, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bigint };
        var target = new NpgsqlParameter { ParameterName = "q", Value = 0L };
        PostgreSqlProvider.CopyParameterValue(source, target);
        await Assert.That(target.ParameterName).IsEqualTo("p");
        await Assert.That(target.NpgsqlDbType).IsEqualTo(NpgsqlTypes.NpgsqlDbType.Bigint);
        await Assert.That((long)target.Value!).IsEqualTo(1L);

        // 非 Npgsql 源 → 走 DbType 分支（SqliteParameter 的 DbType 可读写）
        var plainSource = new SqliteParameter("x", 5);
        DbParameter plainTarget = new NpgsqlParameter { ParameterName = "y", Value = DBNull.Value };
        plainTarget.DbType = System.Data.DbType.Int32;
        PostgreSqlProvider.CopyParameterValue(plainSource, plainTarget);
        await Assert.That(plainTarget.ParameterName).IsEqualTo("x");
        await Assert.That(Convert.ToInt32(plainTarget.Value, System.Globalization.CultureInfo.InvariantCulture))
            .IsEqualTo(5);
    }
}
