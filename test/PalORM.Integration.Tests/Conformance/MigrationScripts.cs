namespace PalORM.Integration.Tests.Conformance;

/// <summary>M1 迁移工具链测试脚本声明——<c>Migrations/</c> 前缀下的 [SqlFile] 方法由源生成器
/// 自动收集为迁移脚本清单（版本名取文件名；down 为 <c>{version}.down.sql</c>）。</summary>
public static partial class MigrationScripts
{
    [SqlFile("Migrations/0001_init.sql")]
    public static partial string Up0001();

    [SqlFile("Migrations/0001_init.down.sql")]
    public static partial string Down0001();

    [SqlFile("Migrations/0002_add_column_and_index.sql")]
    public static partial string Up0002();

    [SqlFile("Migrations/0002_add_column_and_index.down.sql", Provider = "pg")]
    public static partial string Down0002Pg();

    [SqlFile("Migrations/0002_add_column_and_index.down.sql", Provider = "mysql")]
    public static partial string Down0002MySql();

    [SqlFile("Migrations/0002_add_column_and_index.down.sql", Provider = "sqlite")]
    public static partial string Down0002Sqlite();
}
