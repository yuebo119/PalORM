using Npgsql;
using NpgsqlTypes;

namespace PalORM.Core.Tests;

/// <summary>S-02（2026-12-04）前置条件锁定：可空 <c>char?</c> 列首行为 null 时，生成器 binder
/// 不写显式 DbType（<c>DbTypeFor</c> 无 char 映射），PG 参数采样得到
/// <see cref="NpgsqlDbType.Unknown"/>——正是 PG Binary COPY 必须整体回退多值 INSERT 的触发形态。
/// <para>本用例守住"触发形态仍存在"这一事实：若生成器未来为 char 补上 DbType 映射，此测试变红，
/// 提示重新评估 <c>PostgreSqlProvider</c> 的 Unknown 回退分支是否仍有必要（而不是让分支静默
/// 变成死代码）。真库侧行为由 <c>PgCopyUnknownFallbackTests</c> 锁定。</para></summary>
internal sealed class PgCopyUnknownFallbackUnitTests
{
    [Test]
    public async Task CharNullable_FirstRowNull_SamplesUnknownNpgsqlDbType()
    {
        CrudMetadata metadata = PalORM_Runtime.CrudMetadatas[typeof(CharNullableCopyProbe)];
        await Assert.That(metadata.Bindings.CopyWriteRow).IsNotNull();   // 定型 COPY 行写入器支持 char
        await Assert.That(metadata.Bindings.BindInsertValues).IsNotNull();

        using var command = new NpgsqlCommand();
        metadata.Bindings.BindInsert(command, new CharNullableCopyProbe { Id = 1, N = null }, 0);

        NpgsqlParameter parameter = command.Parameters[1];
        await Assert.That(parameter.NpgsqlDbType).IsEqualTo(NpgsqlDbType.Unknown);
    }
}

[Table("char_nullable_copy_probe")]
internal sealed partial class CharNullableCopyProbe
{
    [Key(AutoIncrement = false)] public long Id { get; set; }
    [Column("N")] public char? N { get; set; }
}
