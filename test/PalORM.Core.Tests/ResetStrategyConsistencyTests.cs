using PalORM.MySql;
using PalORM.PostgreSql;
using PalORM.Sqlite;

namespace PalORM.Core.Tests;

/// <summary>S07（2026-12-10）：连接态复位策略与实现的一致性守卫。
/// <para>判据：<see cref="SessionResetStrategy.ResetCommand"/> 策略必须有
/// <c>ResetConnectionStateAsync</c> 覆写（否则复位静默退化为接口默认的无操作）；
/// <c>CloseAndReopen</c>/<c>None</c> 策略下覆写不可达（死代码——CI 覆盖率实测 MySQL 原
/// COM_RESET_CONNECTION 覆写 0% 覆盖，15 行纯分母，已删除）。</para></summary>
public sealed class ResetStrategyConsistencyTests
{
    [Test]
    public async Task ResetStrategy_MatchesResetImplementation()
    {
        await Assert.That(PostgreSqlProvider.SessionResetStrategy)
            .IsEqualTo(SessionResetStrategy.ResetCommand);
        await Assert.That(ResetMethod(typeof(PostgreSqlProvider))).IsNotNull()
            .Because("ResetCommand 策略必须有 ResetConnectionStateAsync 覆写（PG 的 RESET ALL）");

        await Assert.That(MySqlProvider.SessionResetStrategy)
            .IsEqualTo(SessionResetStrategy.CloseAndReopen);
        System.Reflection.MethodInfo? mysqlReset = ResetMethod(typeof(MySqlProvider));
        await Assert.That(mysqlReset).IsNotNull()
            .Because("公共 API 面不得在 MINOR 内删除——覆写保留并标记 Obsolete，8.0.0 删除");
        await Assert.That(mysqlReset!.GetCustomAttributes(typeof(System.ObsoleteAttribute), inherit: false).Length)
            .IsEqualTo(1)
            .Because("CloseAndReopen 策略下该覆写不可达（CI 覆盖率实测 0%），必须标记 Obsolete 声明删除版本");

        await Assert.That(SqliteProvider.SessionResetStrategy)
            .IsEqualTo(SessionResetStrategy.None);
        await Assert.That(ResetMethod(typeof(SqliteProvider))).IsNull()
            .Because("None 策略不做复位");
    }

    /// <summary>Provider 声明的 ResetConnectionStateAsync（接口 static virtual 成员未覆写时类上不存在）。</summary>
    private static System.Reflection.MethodInfo? ResetMethod(Type provider)
        => provider.GetMethod(
            "ResetConnectionStateAsync",
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
}
