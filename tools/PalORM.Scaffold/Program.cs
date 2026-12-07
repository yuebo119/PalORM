using System.Data.Common;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;
using PalORM.Scaffold;

return await Entry.RunAsync(args).ConfigureAwait(false);

namespace PalORM.Scaffold
{
    /// <summary>Scaffold CLI 入口——三方言 schema 反向生成 PalORM 实体类。
    /// <para>用法见 <see cref="PrintUsage"/>；参数解析与输出计划校验在各自方法内，
    /// 保持主流程线性（Sonar S3776 认知复杂度门禁）。</para></summary>
    internal static class Entry
    {
        public static async Task<int> RunAsync(string[] args)
        {
            if (args.Length < 1)
            {
                PrintUsage();
                return 1;
            }

            Options options;
            try
            {
                options = Options.Parse(args);
            }
            catch (ArgumentException ex)
            {
                Console.Error.WriteLine($"错误：{ex.Message}");
                return 1;
            }

            ISchemaProvider provider = CreateProvider(options.Dialect);
            if (!string.IsNullOrEmpty(options.OutputDir) && !Directory.Exists(options.OutputDir))
                Directory.CreateDirectory(options.OutputDir);

            using DbConnection connection = CreateConnection(options.Dialect, options.ConnectionString);
            await connection.OpenAsync().ConfigureAwait(false);

            IReadOnlyList<SchemaTable> allTables = await provider.GetTablesAsync(connection).ConfigureAwait(false);
            if (allTables.Count == 0)
            {
                Console.Error.WriteLine($"警告：未在 {options.Dialect} 数据库中发现任何用户表。");
                return 0;
            }

            IReadOnlyList<SchemaTable> tables = ApplyTableFilter(allTables, options.TableFilter);
            if (tables.Count == 0)
            {
                Console.Error.WriteLine("错误：--table 过滤后没有剩余表。");
                return 1;
            }

            WarnForeignSchemas(tables);
            WarnUnusableTables(tables);

            if (!string.IsNullOrEmpty(options.OutputDir))
            {
                List<string> planErrors = ValidateOutputPlan(
                    tables, options.OutputDir, options.DryRun, options.Overwrite);
                if (planErrors.Count > 0)
                {
                    foreach (string error in planErrors) Console.Error.WriteLine($"错误：{error}");
                    return 1;
                }
            }

            await EmitAsync(tables, options).ConfigureAwait(false);
            return 0;
        }

        /// <summary>逐表生成（stdout 或每表一个文件）。</summary>
        private static async Task EmitAsync(IReadOnlyList<SchemaTable> tables, Options options)
        {
            foreach (SchemaTable table in tables)
            {
                string code = EntityGenerator.Generate(table, options.Dialect, options.Namespace);
                if (string.IsNullOrEmpty(options.OutputDir))
                {
                    Console.WriteLine(code);
                    continue;
                }

                string className = EntityGenerator.ClassName(table.Name);
                string path = Path.Combine(options.OutputDir, $"{className}.cs");
                if (options.DryRun)
                {
                    Console.WriteLine($"将生成: {path}");
                    continue;
                }

                await File.WriteAllTextAsync(path, code).ConfigureAwait(false);
                Console.WriteLine($"生成: {path}");
            }
        }

        // === 参数解析：--key value 与布尔开关 ===
        private sealed record Options(
            string ConnectionString,
            SchemaDialect Dialect,
            string Namespace,
            string? OutputDir,
            string? TableFilter,
            bool DryRun,
            bool Overwrite)
        {
            public static Options Parse(string[] args)
            {
                string connectionString = args[0];
                string dialectArg = OptionValue(args, "--dialect") ?? "sqlite";
                string targetNamespace = OptionValue(args, "--namespace")
                    ?? Environment.GetEnvironmentVariable("PALORM_SCAFFOLD_NAMESPACE")
                    ?? "Models";
                // 兼容旧位置参数：args[1] 不以 -- 开头则当 namespace
                if (args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal)
                    && !args.Contains("--namespace"))
                {
                    targetNamespace = args[1];
                }

                return new Options(
                    connectionString,
                    ParseDialect(dialectArg),
                    targetNamespace,
                    OptionValue(args, "--output"),
                    OptionValue(args, "--table"),
                    args.Contains("--dry-run"),
                    args.Contains("--overwrite"));
            }

            private static SchemaDialect ParseDialect(string dialectArg)
                => dialectArg.ToLowerInvariant() switch
                {
                    "sqlite" or "sql" => SchemaDialect.Sqlite,
                    "pg" or "postgres" or "postgresql" => SchemaDialect.PostgreSql,
                    "mysql" or "my" => SchemaDialect.MySql,
                    _ => throw new ArgumentException(
                        $"无效的 dialect: '{dialectArg}'。支持: sqlite | pg | mysql"),
                };

            private static string? OptionValue(string[] args, string key)
            {
                int idx = Array.IndexOf(args, key);
                return idx >= 0 && idx + 1 < args.Length ? args[idx + 1] : null;
            }
        }

        /// <summary>--table 过滤（拼错的表名必须响亮告警，不能静默生成 0 张表）。</summary>
        private static IReadOnlyList<SchemaTable> ApplyTableFilter(IReadOnlyList<SchemaTable> all, string? filterArg)
        {
            if (string.IsNullOrEmpty(filterArg)) return all;
            var wanted = new HashSet<string>(
                filterArg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                StringComparer.OrdinalIgnoreCase);
            List<SchemaTable> selected = [.. all.Where(t => wanted.Contains(t.Name))];
            string[] unmatched =
                [.. wanted.Where(w => !all.Any(t => string.Equals(t.Name, w, StringComparison.OrdinalIgnoreCase)))];
            if (unmatched.Length > 0)
                Console.Error.WriteLine($"警告：以下 --table 名称未匹配到任何表：{string.Join(", ", unmatched)}");
            return selected;
        }

        /// <summary>不可用形态汇总：无主键表（PALORM001）与复合主键表（PALORM019）在生成物里
        /// 有注释，这里再集中报一次——大库批量生成时 stderr 一眼可见哪些表需要人工处理。</summary>
        private static void WarnUnusableTables(IReadOnlyList<SchemaTable> tables)
        {
            string[] noKey =
                [.. tables.Where(t => !t.Columns.Any(static c => c.IsPrimaryKey)).Select(t => t.Name)];
            if (noKey.Length > 0)
            {
                Console.Error.WriteLine(
                    $"警告：{noKey.Length} 张表无主键（PalORM 需要 [Key]，PALORM001）：{string.Join(", ", noKey)}");
            }

            string[] multiKey =
                [.. tables.Where(t => t.Columns.Count(static c => c.IsPrimaryKey) > 1).Select(t => t.Name)];
            if (multiKey.Length > 0)
            {
                Console.Error.WriteLine(
                    $"警告：{multiKey.Length} 张表为复合主键（PalORM 只支持单主键，PALORM019）：{string.Join(", ", multiKey)}");
            }
        }

        /// <summary>多 schema 告警：PalORM [Table] 注解不支持 schema 限定。</summary>
        private static void WarnForeignSchemas(IReadOnlyList<SchemaTable> tables)
        {
            string[] foreignSchemas = [.. tables
                .Select(t => t.Schema)
                .Where(s => s is not null && !string.Equals(s, "public", StringComparison.OrdinalIgnoreCase))
                .Select(s => s!)
                .Distinct(StringComparer.OrdinalIgnoreCase)];
            foreach (string schema in foreignSchemas)
            {
                Console.Error.WriteLine(
                    $"警告：检测到非 public schema '{schema}'。PalORM 的 [Table] 注解不支持 schema 限定，"
                    + "生成物按连接串的 search_path 解析表名——请确保运行连接指向该 schema。");
            }
        }

        /// <summary>输出目录模式的前置校验（类名冲突与覆盖保护）。</summary>
        private static List<string> ValidateOutputPlan(
            IReadOnlyList<SchemaTable> tables, string outputDir, bool dryRun, bool overwrite)
        {
            List<string> errors = [];
            foreach (IGrouping<string, SchemaTable> classGroup in tables
                .GroupBy(table => EntityGenerator.ClassName(table.Name)))
            {
                List<string> sources = [.. classGroup.Select(table => table.Name)];
                if (sources.Count > 1)
                    errors.Add($"类名 {classGroup.Key} 同时来自表 {string.Join(", ", sources)}"
                        + "——请用 --table 分批生成或先重命名表。");
            }
            if (errors.Count > 0 || dryRun || overwrite) return errors;

            List<string> existing = [.. tables
                .Select(table => Path.Combine(outputDir, $"{EntityGenerator.ClassName(table.Name)}.cs"))
                .Where(File.Exists)];
            if (existing.Count > 0)
            {
                errors.Add($"{existing.Count} 个目标文件已存在（可能已被手工修改），确认要覆盖请加 --overwrite："
                    + string.Join(", ", existing.Select(Path.GetFileName)));
            }
            return errors;
        }

        private static ISchemaProvider CreateProvider(SchemaDialect dialect)
            => dialect switch
            {
                SchemaDialect.Sqlite => new SqliteSchemaProvider(),
                SchemaDialect.PostgreSql => new PostgreSqlSchemaProvider(),
                SchemaDialect.MySql => new MySqlSchemaProvider(),
                _ => throw new InvalidOperationException($"Unsupported dialect: {dialect}"),
            };

        private static DbConnection CreateConnection(SchemaDialect dialect, string connectionString)
            => dialect switch
            {
                SchemaDialect.Sqlite => new SqliteConnection(connectionString),
                SchemaDialect.PostgreSql => new NpgsqlConnection(connectionString),
                SchemaDialect.MySql => new MySqlConnection(connectionString),
                _ => throw new InvalidOperationException($"Unsupported dialect: {dialect}"),
            };

        private static void PrintUsage()
        {
            Console.Error.WriteLine("PalORM Scaffold — 三 Provider schema → C# entity generator");
            Console.Error.WriteLine("Usage: dotnet run -- <connection-string> [--dialect sqlite|pg|mysql] [--namespace NS] [--output DIR]");
            Console.Error.WriteLine("       [--table a,b] [--dry-run] [--overwrite]");
            Console.Error.WriteLine("  --dialect     sqlite (默认) | pg | mysql");
            Console.Error.WriteLine("  --namespace   生成的命名空间（默认 Models，或读 PALORM_SCAFFOLD_NAMESPACE）");
            Console.Error.WriteLine("  --output      输出目录（默认 stdout，每张表一个 class）");
            Console.Error.WriteLine("  --table       只生成指定表（逗号分隔，大小写不敏感）；未匹配的表名会告警");
            Console.Error.WriteLine("  --dry-run     只列出将生成的文件，不写盘");
            Console.Error.WriteLine("  --overwrite   允许覆盖已存在的文件（默认拒绝，防覆盖手改过的实体）");
        }
    }
}
