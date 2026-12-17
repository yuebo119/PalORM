using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace PalORM.Core.Tests;

/// <summary>公共 API 约定的反射门禁（API-01/API-05，方案 §7.3）。
/// <para><b>为什么靠反射</b>：链式方法的清单不手工维护——任何人新增返回
/// <c>QueryBuilder&lt;T&gt;</c> 的公开方法而漏标 <c>[MustUseReturnValue]</c> 时，
/// 本测试直接变红，清单随源码自动扩展。</para>
/// <para><b>特性身份</b>：<c>MustUseReturnValueAttribute</c> 是 Core 内的 internal
/// polyfill（net11.0 BCL 无此类型，见方案 §4.1 实测修正）。断言按
/// <see cref="MemberInfo.GetCustomAttributes(bool)"/> 的运行时类型匹配，
/// 不依赖调用方 using。</para>
/// </summary>
public sealed class PublicApiConventionTests
{
    private static readonly Type _mustUseReturnValueType = typeof(MustUseReturnValueAttribute);

    private static bool ReturnsQueryBuilder(MethodInfo method)
        => method.ReturnType.IsGenericType
            && method.ReturnType.GetGenericTypeDefinition() == typeof(QueryBuilder<>);

    private static bool HasMustUseReturnValue(MemberInfo member)
        => member.GetCustomAttributes(inherit: false).Any(a => a.GetType() == _mustUseReturnValueType);

    /// <summary>所有返回 <c>QueryBuilder&lt;T&gt;</c> 的公开实例方法必须标
    /// <c>[MustUseReturnValue]</c>——链式调用丢弃返回值即条件静默丢失（P1-01）。</summary>
    [Test]
    public async Task QueryBuilderChainMethods_AllCarryMustUseReturnValue()
    {
        MethodInfo[] chainMethods = typeof(QueryBuilder<>)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(static m => !m.IsSpecialName)
            .Where(ReturnsQueryBuilder)
            .ToArray();

        // 不断言具体数量：链式方法清单随 API 演进（如 API-09 的 JoinRelated 族）自然扩展，
        // 本门禁的判据是"每个返回 QueryBuilder<T> 的公开方法都带特性"，缺失列表为空即通过。
        string[] missing = chainMethods
            .Where(m => !HasMustUseReturnValue(m))
            .Select(m => m.Name)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        await Assert.That(string.Join(", ", missing)).IsEmpty();
    }

    /// <summary>反向验证（方案 §7.5）：判定逻辑对未标注成员必须返回 false，
    /// 证明上面的漏标检测不是恒真断言。</summary>
    [Test]
    public async Task ConventionCheck_DetectsUnannotatedMember()
    {
        MethodInfo unannotated = typeof(string).GetMethod(nameof(ToString), Type.EmptyTypes)!;
        await Assert.That(HasMustUseReturnValue(unannotated)).IsFalse();
    }

    /// <summary>方案 §7.1 的 24 个内部契约类型（已标 6 + 补标 12 + T12 增补 2 + G01 增补 1 + M1 增补 2 + MigrationRegistry）。
    /// 类型必须存在且带 <c>[EditorBrowsable(Never)]</c>——清单随 §7.1 演进时在这里同步，缺类型同样判红。</summary>
    private static readonly string[] _internalContractTypeNames =
    [
        "BulkOperationFramework", "CrudMetadata", "IdentifierSafety", "MultiValueBulkInsert",
        "RowPreparedBulkInsert", "SqlLimits",
        "CrudBindings", "CrudColumns", "RegistryFragment", "EntityRuntimeInfo", "PalORM_Runtime",
        "IBinaryRowSink", "CommandSqlSet", "CommandSqlByDialect", "BulkContext",
        "CreateTableSqlSet", "CreateIndexSqlSet", "ResilienceExecutor",
        // T12（2026-12-06）：生成代码引用但此前漏名单（P2-3）。
        "ParameterNameCache", "EntityFeatures",
        // G01（2026-12-14）：CommandSqlSet 的 UPSERT 两个成员改发切段描述，生成代码引用本类型。
        "UpsertSqlParts",
        // M1（2026-12-15）：生成器发射的成员型查询转换元数据，生成代码直接引用但非用户 API。
        "ColumnValueConversionKind", "ColumnValueConverter",
        // M1 迁移工具链（2026-12-17）：生成器清单在模块初始化期调用注册，非用户 API。
        "MigrationRegistry",
    ];

    [Test]
    public async Task InternalContractTypes_AreAllEditorBrowsableNever()
    {
        string[] missing = _internalContractTypeNames.Where(name =>
        {
            Type? type = typeof(QueryBuilder<>).Assembly.GetType("PalORM." + name, throwOnError: false);
            return type is null
                || type.GetCustomAttribute<EditorBrowsableAttribute>(inherit: false)?.State
                    != EditorBrowsableState.Never;
        }).ToArray();

        await Assert.That(string.Join(", ", missing)).IsEmpty();
    }

    /// <summary>§7.3 第 2 条：公开 awaitable 方法名以 Async 结尾。排除两类：
    /// ① IDbProvider 的 static virtual 约定方法（名字由接口契约定义）；
    /// ② 事务作用域 API <c>WithTransaction</c>/<c>WithTransactionRetry</c>（既有公开名，
    /// 语义是"在事务作用域内执行委托"而非异步动词；改名属 MAJOR，登记于 API 设计规范 §2）。</summary>
    [Test]
    public async Task PublicAwaitableMethods_AreNamedAsync()
    {
        Assembly core = typeof(QueryBuilder<>).Assembly;
        Type[] providerContracts = [typeof(IDbProvider)];
        string[] violations = core.GetExportedTypes()
            .Where(t => !providerContracts.Contains(t))
            .SelectMany(t => t.GetMethods(
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Where(m => !m.IsSpecialName)
            .Where(m => ReturnsAwaitable(m.ReturnType))
            .Where(m => !m.Name.EndsWith("Async", StringComparison.Ordinal))
            .Where(m => m.Name is not ("ExecuteWithResilience" or "WithTransaction" or "WithTransactionRetry" or "WithTransactionResult"))
            .Select(m => $"{m.DeclaringType!.Name}.{m.Name}")
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        await Assert.That(string.Join(", ", violations)).IsEmpty();
    }

    private static bool ReturnsAwaitable(Type type)
        => type == typeof(Task) || type == typeof(ValueTask)
            || (type.IsGenericType
                && (type.GetGenericTypeDefinition() == typeof(Task<>)
                    || type.GetGenericTypeDefinition() == typeof(ValueTask<>)));

    /// <summary>§7.3 第 4 条：公开类型都有 XML doc 条目（构建开启 GenerateDocumentationFile）。
    /// 断言读取与程序集同名的 .xml（构建输出目录），泛型/嵌套名的 XML 形态按反射全名转换。</summary>
    [Test]
    public async Task PublicTypes_AllHaveXmlDocEntries()
    {
        Assembly core = typeof(QueryBuilder<>).Assembly;
        string xmlPath = Path.ChangeExtension(core.Location, ".xml");
        await Assert.That(File.Exists(xmlPath)).IsTrue();
        string xml = await File.ReadAllTextAsync(xmlPath);

        string[] missing = core.GetExportedTypes()
            .Where(t => !t.IsNested)
            .Select(t => t.FullName ?? t.Name)
            .Where(fullName => !xml.Contains($"name=\"T:{fullName.Replace('+', '.')}\"", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToArray();

        await Assert.That(string.Join(", ", missing)).IsEmpty();
    }

    /// <summary>I6（方案 §4.2，2026-12-05）：入口可数——每个域的公共入口数有基线，超过基线即红。
    /// <para>本门禁是「防止 API 面继续膨胀」的刹车：新增第 4 个同类入口必须先说明为何既有入口
    /// 不可替代，然后显式更新本基线（更新本身就是评审证据）。基线口径：反射 DeclaredOnly 的
    /// 公开实例方法（排除属性访问器）与公开实例属性数。</para>
    /// <para>2026-12-05 基线：DataSession 68/3（新增 AddCommandInterceptor 后）、
    /// QueryBuilder 49/1、DbOptions 9/30（新增 CommandInterceptors/InterceptInternalCommands/
    /// EnableCommandTracing/EnableCommandMetrics 后）。</para>
    /// <para>2026-12-11 更新：DbOptions 9/32——迁移锁新增 EnableMigrationLock 与
    /// MigrationLockTimeout。既有入口不可替代：前者的语义是「迁移 DDL 期间持库级命名锁」，
    /// 与 CommandTimeout（单命令上限）、ConnectionTimeout（建连上限）不同；后者是锁等待上限，
    /// 零值与无限值有独立语义（立即失败/无限等待），并入 CommandTimeout 会让迁移等待
    /// 受执行超时配置牵制。</para>
    /// <para>2026-12-13 更新：DbOptions 9/33——S01 新增 ConnectionStringTuning（连接串调优
    /// 显式清单）。既有入口不可替代：6 个个体字段（MaxPoolSize 等）只覆盖池参数与预编译，
    /// 无法表达「显式给出布尔旋钮（AutoEnlist/Enlist/AllowLoadLocalInfile 等）」与三态语义；
    /// 拆成 14 个独立可空属性会把同类入口碎片化到不可维护。</para></summary>
    [Test]
    public async Task EntryCountWithinBaseline()
    {
        var baseline = new (Type Type, int MaxMethods, int MaxProperties)[]
        {
            (typeof(DataSession<>), 68, 3),
            (typeof(QueryBuilder<>), 49, 1),
            (typeof(DbOptions), 9, 33),
        };
        var overflows = new List<string>();
        foreach ((Type type, int maxMethods, int maxProperties) in baseline)
        {
            int methods = type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Count(static m => !m.IsSpecialName);
            int properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Length;
            if (methods > maxMethods)
                overflows.Add($"{type.Name}: {methods} 个公开方法 > 基线 {maxMethods}");
            if (properties > maxProperties)
                overflows.Add($"{type.Name}: {properties} 个公开属性 > 基线 {maxProperties}");
        }

        await Assert.That(string.Join("; ", overflows)).IsEmpty()
            .Because("新增同类入口须说明既有入口为何不可替代，并显式更新本基线（I6，方案 §4.2）");
    }
}
