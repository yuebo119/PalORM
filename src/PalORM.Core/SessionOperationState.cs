using System.Data.Common;

namespace PalORM;

/// <summary>协调单个 DataSession 的数据库操作、事务逻辑流与释放生命周期。
/// <para><b>v4.5 极致优化</b>：TCS 延迟创建（-88B/操作），Exit 不写 AsyncLocal（-300B EC 拷贝）。
/// 合计 -388B/操作（55%）。owner 保持 object? + ReferenceEquals 语义不变。</para></summary>
internal sealed class SessionOperationState
{
    /// <summary>Dispose 等待活动操作的上限默认值（5 分钟）。正常操作受 CommandTimeout 约束
    /// 远早于此完成；触发即说明存在永不完成的租约（如被放弃的枚举器）。</summary>
    internal static readonly TimeSpan DefaultDisposeWaitTimeout = TimeSpan.FromMinutes(5);

    /// <summary>Dispose 等待活动操作的上限（默认 <see cref="DefaultDisposeWaitTimeout"/>）。
    /// <para><b>评审 2026-09-02 结构化</b>：原为 internal static 可写属性，"单读母模式契约"
    /// （ITM-581/629/r5-A1）靠人工纪律约束全部消费点单次读取——该纪律已被两次双读事故证伪。
    /// 改为实例状态：生产路径只读（值在首个操作前固定），internal setter 仅供测试在
    /// 会话构造后、首个操作前设置。各消费点的"读一次入局部"保留为防御习惯，不再承担
    /// 跨线程一致性的正确性职责。GridReader 经构造注入引用同一实例。</para></summary>
    internal TimeSpan DisposeWaitTimeout { get; set; } = DefaultDisposeWaitTimeout;

    /// <summary>单轮事务上下文（T1/T2/T4，2026-12-15 全量代码复核）：每次真正开启事务流
    /// （或 Bulk 自开事务作用域）创建独立实例，承载回填队列、版本回滚日志与所有权身份。
    /// <para><b>为什么不能复用会话对象自身当身份</b>：同一会话连续两轮事务会让 AsyncLocal
    /// 中捕获的值与下一轮相等（T2），上一轮派生的子任务仍能通过归属检查。独立实例 + Active
    /// 标志让旧身份在退出后失效。</para>
    /// <para><b>为什么回填列表挂在上下文而非会话</b>：嵌套事务被拒时内层不持有上下文，收尾
    /// 逻辑碰不到外层的延迟标志与列表（T1）。</para></summary>
    internal sealed class TransactionContext
    {
        internal TransactionContext(TransactionContext? previousOwner, bool defersPostCommitActions)
        {
            PreviousOwner = previousOwner;
            DefersPostCommitActions = defersPostCommitActions;
        }

        /// <summary>进入本事务流前异步流中已有的上下文值——退出时恢复（T2）。</summary>
        internal TransactionContext? PreviousOwner { get; }

        /// <summary>本轮是否由 PalORM 持有提交权（提交成功后才回放回填）。</summary>
        internal bool DefersPostCommitActions { get; }

        /// <summary>事务流存活期间为 true；退出后置 false，旧任务据此拒绝。</summary>
        internal bool Active { get; set; } = true;

        private List<(Action<object, long> Backfill, object Entity, long Id)>? _postCommitBackfills;

        internal void AddBackfill(Action<object, long> backfill, object entity, long id)
            => (_postCommitBackfills ??= []).Add((backfill, entity, id));

        internal List<(Action<object, long> Backfill, object Entity, long Id)>? TakeBackfills()
        {
            List<(Action<object, long> Backfill, object Entity, long Id)>? backfills = _postCommitBackfills;
            _postCommitBackfills = null;
            return backfills;
        }

        internal void DiscardBackfills() => _postCommitBackfills = null;

        private struct VersionJournalEntry
        {
            public object Entity;
            public Func<object, long> Read;
            public Action<object, long> Write;
            public long Original;
            public long LastWritten;
        }

        private List<VersionJournalEntry>? _versionJournal;

        /// <summary>T3：事务内记录实体首次修改前的版本与 ORM 最近写入的版本。
        /// 增量在语句成功后立即执行（同对象连续更新才能拿到新版本），回滚确认时按日志还原。</summary>
        internal void IncrementVersionTracked(
            object entity, Func<object, long> read, Action<object, long> write, Action<object> increment)
        {
            List<VersionJournalEntry> journal = _versionJournal ??= [];
            int index = -1;
            for (int i = 0; i < journal.Count; i++)
            {
                if (ReferenceEquals(journal[i].Entity, entity))
                {
                    index = i;
                    break;
                }
            }
            long original = index < 0 ? read(entity) : journal[index].Original;
            increment(entity);
            long written = read(entity);
            var entry = new VersionJournalEntry
            {
                Entity = entity,
                Read = read,
                Write = write,
                Original = original,
                LastWritten = written
            };
            if (index < 0) journal.Add(entry);
            else journal[index] = entry;
        }

        /// <summary>确认回滚：只还原仍等于 ORM 最近写入值的对象（调用方在事务内另行改过则保留）。</summary>
        internal void RollbackVersions()
        {
            List<VersionJournalEntry>? journal = _versionJournal;
            _versionJournal = null;
            if (journal is null) return;
            foreach (VersionJournalEntry entry in journal)
            {
                if (entry.Read(entry.Entity) == entry.LastWritten)
                    entry.Write(entry.Entity, entry.Original);
            }
        }

        /// <summary>提交成功：丢弃版本日志。</summary>
        internal void ClearVersionJournal() => _versionJournal = null;
    }

    private readonly Lock _sync = new();
    private readonly AsyncLocal<object?> _currentOperationOwner = new();
    private readonly AsyncLocal<TransactionContext?> _currentTransactionOwner = new();
    // v4.5：TCS 延迟创建 -- 仅 Dispose/WaitForActive 需要等待时才创建
    private TaskCompletionSource? _activeOperation;
    private TaskCompletionSource? _activeTransaction;
    private object? _activeOperationOwner;
    private Task? _disposeTask;
    private bool _fastDisposeRunning;
    private TaskCompletionSource? _fastDisposeReady;
    private DbTransaction? _transaction;
    private object? _transactionOperationOwner;
    // ITM-640 收口（评审 P1-2）：外部 UseTransaction 设入的事务被外部 Dispose 后，
    // GetActiveTransaction 原本静默清空返回 null——后续命令以自动提交执行，
    // 写操作丢失事务隔离而无任何反馈（与 ITM-596 设置守卫、ITM-524 QueryBuilder
    // 绑定守卫不对称）。_externalTransaction 记录当前事务是否来自 UseTransaction：
    // 外部事务失效 → 响亮失败；内部事务（BeginTransactionAsync 经 PublishTransaction
    // 登记）完成后的残留 → 保持静默清理（手动 begin→commit→dispose→继续用会话是正常流程）。
    private bool _externalTransaction;
    // 说明：RestoreTransaction 还原目标恒为内部发布的事务或空——WithTransaction 在存在
    // 活动事务时被嵌套守卫拒绝（BeginTransactionCoreAsync），ToPageAsync 仅在无活动事务时
    // 自开并发布。因此收口后无需保存/还原"被覆盖事务的外部性"，复位为 false 即正确。
    private TransactionContext? _transactionOwner;
    /// <summary>当前承载回填/版本日志归属的事务作用域（WithTransaction 流或 Bulk 自开事务）。</summary>
    private TransactionContext? _transactionScope;
    private List<IAsyncDisposable>? _transactionResources;
    private bool _transactionCompleting;

    // ─── C6 / OPT-2（2026-12-03）：单字原子门禁状态机 ──
    // Bit 0       : Active（独占操作在飞）
    // Bit 1       : HasWaiter（DisposeAsync 或事务收口正在等待活动操作排空）
    // Bit 2..3    : Lifecycle（0=Active, 1=Disposing, 2=Disposed, 3=Parked）
    // Bit 4       : HasTxFlow（活动事务流）
    // Bit 8..15   : ParallelReadScopes（并行读作用域深度，0..255）
    // Bit 16..23  : ActiveReadLeases（在飞并行读租约计数，0..255）
    // 所有写入路径（含锁内路径）统一经 Interlocked.CompareExchange 原子流转，
    // 热路径 Enter/EnterReadOnly/Exit 各 1 条 CAS 零锁，彻底消除 Dekker Store-Load 重排与跨字段撕裂。
    private const int ActiveBit = 1 << 0;
    private const int HasWaiterBit = 1 << 1;
    private const int LifecycleShift = 2;
    private const int LifecycleMask = 0b11 << LifecycleShift;
    private const int LifecycleActive = 0 << LifecycleShift;
    private const int LifecycleDisposing = 1 << LifecycleShift;
    private const int LifecycleDisposed = 2 << LifecycleShift;
    private const int LifecycleParked = 3 << LifecycleShift;
    private const int HasTxFlowBit = 1 << 4;
    private const int ParallelScopeShift = 8;
    private const int ParallelScopeMask = 0xFF << ParallelScopeShift;
    private const int ParallelScopeUnit = 1 << ParallelScopeShift;
    private const int ReadLeaseShift = 16;
    private const int ReadLeaseMask = 0xFF << ReadLeaseShift;
    private const int ReadLeaseUnit = 1 << ReadLeaseShift;

    private int _packedState;

    /// <summary>供测试观察生命周期状态（0=Active, 1=Disposing, 2=Disposed, 3=Parked）。</summary>
    internal int LifecycleStateForTests => (Volatile.Read(ref _packedState) & LifecycleMask) >> LifecycleShift;

    private static int GetLifecycle(int packed) => packed & LifecycleMask;
    private static int GetParallelScopes(int packed) => (packed & ParallelScopeMask) >>> ParallelScopeShift;
    private static int GetReadLeases(int packed) => (packed & ReadLeaseMask) >>> ReadLeaseShift;

    /// <summary>原子更新 _packedState：循环 CAS 直至成功，返回更新前的快照值。</summary>
    private int AtomicTransformState(Func<int, int> transform)
    {
        while (true)
        {
            int current = Volatile.Read(ref _packedState);
            int next = transform(current);
            if (next == current || Interlocked.CompareExchange(ref _packedState, next, current) == current)
                return current;
        }
    }

    private void SetLifecycleAtomic(int targetLifecycle)
    {
        while (true)
        {
            int current = Volatile.Read(ref _packedState);
            int next = (current & ~LifecycleMask) | targetLifecycle;
            if (next == current || Interlocked.CompareExchange(ref _packedState, next, current) == current)
                return;
        }
    }

    internal enum ParkResult
    {
        Parked,
        AlreadyParked,
        TornDown,
    }

    internal ParkResult Park()
    {
        lock (_sync)
        {
            while (true)
            {
                int current = Volatile.Read(ref _packedState);
                if (TryGetTerminalParkResult(current, out ParkResult terminal))
                    return terminal;
                ThrowIfParkBlocked(current);
                int next = (current & ~LifecycleMask) | LifecycleParked;
                if (Interlocked.CompareExchange(ref _packedState, next, current) != current)
                    continue;
                _transaction = null;
                _transactionOperationOwner = null;
                _externalTransaction = false;
                return ParkResult.Parked;
            }
        }
    }

    private static bool TryGetTerminalParkResult(int packed, out ParkResult result)
    {
        int lifecycle = GetLifecycle(packed);
        if (lifecycle == LifecycleParked)
        {
            result = ParkResult.AlreadyParked;
            return true;
        }
        if (lifecycle is LifecycleDisposing or LifecycleDisposed)
        {
            result = ParkResult.TornDown;
            return true;
        }
        result = default;
        return false;
    }

    private void ThrowIfParkBlocked(int current)
    {
        if ((current & ActiveBit) != 0 || GetReadLeases(current) > 0)
            throw new InvalidOperationException(
                "Cannot return this DataSession to its pool while an operation is still in flight; " +
                "always consume enumerators with 'await foreach' and complete operations before disposing.");
        if (GetParallelScopes(current) > 0)
            throw new InvalidOperationException(
                "Cannot return this DataSession to its pool while a parallel-read scope is active; " +
                "dispose the scope first.");
        if ((current & HasTxFlowBit) != 0 || _transactionOwner is not null)
            throw new InvalidOperationException(
                "Cannot return this DataSession to its pool while a transaction flow is active.");
        if (IsTransactionAlive(_transaction))
            throw new InvalidOperationException(
                "Cannot return this DataSession to its pool with an active transaction; " +
                "commit or roll it back first.");
    }

    /// <summary>租出（从池中取出时复位驻留态）。</summary>
    internal void Unpark()
    {
        lock (_sync)
        {
            while (true)
            {
                int current = Volatile.Read(ref _packedState);
                if (GetLifecycle(current) != LifecycleParked)
                    break;
                int next = (current & ~LifecycleMask) | LifecycleActive;
                if (Interlocked.CompareExchange(ref _packedState, next, current) == current)
                    break;
            }
            // 池化会话跨租期：新租期可能在另一条异步流上开始，AsyncLocal 的原值不随本实例
            // 迁移——必须让首次预热重新写槽（否则每次操作都要在 Enter 内回落到写入路径）。
            _prewarmed = false;
        }
    }

    internal SessionOperationLease Enter(object? owner = null)
    {
        // R2-#9：owner 重入快路径——事务/编排循环内每行一次的 Enter 免锁。
        if (owner is not null && CanFastReenterOwner(owner))
            return default;

        // C6 / OPT-2：单条 CAS 原子判定空闲并独占占位（零锁、零 Store-Load 重排窗口）。
        // 空闲态仍须确认当前异步流未携带已结束事务的上下文；该检查放在 CAS 之前，
        // 避免旧流绕过锁内 ThrowIfEnterBlocked 的归属守卫。
        if (owner is null
            && _currentTransactionOwner.Value is null
            && Interlocked.CompareExchange(ref _packedState, ActiveBit, 0) == 0)
            return CompleteFastEnter();

        lock (_sync)
        {
            return EnterLocked(owner);
        }
    }

    private SessionOperationLease CompleteFastEnter()
    {
        _activeOperationOwner = this;
        if (!ReferenceEquals(_currentOperationOwner.Value, this))
            _currentOperationOwner.Value = this;
        CompletedOps++;
        return new SessionOperationLease(this, this);
    }

    /// <summary>Enter 的锁内主体——<see cref="Enter"/> 慢路径与 <see cref="EnterReadOnly"/>
    /// （作用域外）共用，后者借此避免"锁内再调 Enter"的嵌套取锁。</summary>
    private SessionOperationLease EnterLocked(object? owner)
    {
        while (true)
        {
            int current = Volatile.Read(ref _packedState);
            bool active = (current & ActiveBit) != 0;
            bool ownedOperation = active
                && owner is not null
                && ReferenceEquals(owner, _activeOperationOwner);
            ThrowIfEnterBlocked(current, ownedOperation);
            if (active || GetReadLeases(current) > 0)
            {
                if (ownedOperation)
                    return default;
                throw new InvalidOperationException(
                    "DataSession already has an active database operation.");
            }

            // 原子认领 ActiveBit（防止与并发无锁 Enter 争抢）
            if (Interlocked.CompareExchange(ref _packedState, current | ActiveBit, current) != current)
                continue;

            _activeOperationOwner = this;
            if (!ReferenceEquals(_currentOperationOwner.Value, _activeOperationOwner))
                _currentOperationOwner.Value = _activeOperationOwner;
            CompletedOps++;
            _activeOperation = null;
            return new SessionOperationLease(this, _activeOperationOwner);
        }
    }

    /// <summary>配置门（EC 包含绊线轮，2026-10-14）：同步配置方法（IgnoreFilters/WithTenant/
    /// AddInterceptor/WithIsolationLevel/UpdateResilience）的互斥门禁——守卫与 <see cref="Enter"/>
    /// 逐位一致，但不做 AsyncLocal owner 写。</summary>
    internal SessionOperationLease EnterConfigGate()
    {
        lock (_sync)
        {
            while (true)
            {
                int current = Volatile.Read(ref _packedState);
                ThrowIfEnterBlocked(current, false);
                if ((current & ActiveBit) != 0 || GetReadLeases(current) > 0)
                {
                    throw new InvalidOperationException(
                        "DataSession already has an active database operation.");
                }
                if (Interlocked.CompareExchange(ref _packedState, current | ActiveBit, current) != current)
                    continue;
                _activeOperationOwner = this;
                _activeOperation = null;
                return new SessionOperationLease(this, _activeOperationOwner);
            }
        }
    }

    /// <summary>Enter 的前两段守卫：终态/释放中拒绝与事务流归属校验（锁内调用）。</summary>
    private void ThrowIfEnterBlocked(int packedState, bool ownedOperation)
    {
        int lifecycle = GetLifecycle(packedState);
        TransactionContext? captured = _currentTransactionOwner.Value;
        bool currentTransaction = IsCurrentTransactionFlowLocked();
        ObjectDisposedException.ThrowIf(
            lifecycle is LifecycleDisposed or LifecycleParked
            || (lifecycle == LifecycleDisposing && !ownedOperation && !currentTransaction),
            this);
        if (_transactionCompleting && currentTransaction && !ownedOperation)
        {
            throw new InvalidOperationException(
                "The active transaction flow is completing.");
        }
        if (captured is not null && !currentTransaction)
        {
            throw new InvalidOperationException(
                _transactionOwner is not null
                    ? "The active transaction belongs to another asynchronous flow."
                    : "The transaction associated with the current asynchronous flow has already completed.");
        }
        if (_transactionOwner is not null && !currentTransaction)
        {
            throw new InvalidOperationException(
                "The active transaction belongs to another asynchronous flow.");
        }
    }

    /// <summary>当前异步流是否正拥有本会话的活动事务流（锁内或单线程读）。</summary>
    private bool IsCurrentTransactionFlowLocked()
        => _transactionOwner is { Active: true } owner
            && ReferenceEquals(owner, _currentTransactionOwner.Value);

    /// <summary>R2-#9：owner 重入快路径的只读判定。
    /// 无事务流时若当前异步流仍捕获了已结束事务的上下文，须回落到慢路径由守卫拒绝（T2）。</summary>
    private bool CanFastReenterOwner(object owner)
    {
        int packed = Volatile.Read(ref _packedState);
        if ((packed & ActiveBit) == 0
            || !ReferenceEquals(Volatile.Read(ref _activeOperationOwner), owner))
            return false;
        if ((packed & HasTxFlowBit) != 0)
            return IsCurrentTransactionFlowLocked();
        return _currentTransactionOwner.Value is null;
    }

    /// <summary>并行只读租约上限（ARCH-001，2026-09-23）——作用域内允许的并发只读操作数。</summary>
    internal const int MaxParallelReads = 8;

    // ITM-863（r23）：Dispose 等待面纳入在飞读租约——计数归零时完成该 TCS。
    private TaskCompletionSource? _readLeasesDrained;
    private readonly AsyncLocal<int> _readLeaseDepth = new();

    /// <summary>是否处于并行读作用域（供 DataSession 的读连接池判断）。</summary>
    internal bool ParallelReadsEnabled => GetParallelScopes(Volatile.Read(ref _packedState)) > 0;

    /// <summary>进入并行读作用域（ARCH-001）——可嵌套，深度归零即恢复单活动门禁。
    /// <para><b>F05（2026-12-04，P1-01）</b>：活动事务与并行读作用域互斥——原实现只在
    /// 作用域内的读操作进入时才发现冲突，错误信息是泛化的"已有活动操作"；先 Begin 再
    /// ForParallelReads 会静默建作用域并在首个读上失败。入口显式拒绝给出可定位的错误。</para></summary>
    internal void EnterParallelReadScope()
    {
        lock (_sync)
        {
            if (_transactionOwner is not null)
            {
                throw new InvalidOperationException(
                    "Cannot enter a parallel read scope while a transaction is active on this DataSession. "
                    + "Complete or dispose the transaction before using ForParallelReads.");
            }
            // P1-6（2026-12-05）：手动 BeginTransactionAsync 发布的事务只设 _transaction，
            // 不设 _transactionOwner——上面的守卫看不见它，并行读会走池连接在事务外执行，
            // 与同一会话内的写入形成读写不一致。事务是否"活动"以句柄存活为准。
            if (_transaction is not null && IsTransactionAlive(_transaction))
            {
                throw new InvalidOperationException(
                    "Cannot enter a parallel read scope while a transaction is active on this DataSession. "
                    + "Complete or dispose the transaction before using ForParallelReads.");
            }
            AtomicTransformState(static s =>
            {
                int depth = GetParallelScopes(s);
                if (depth >= 255)
                    throw new InvalidOperationException("Parallel read scope nesting limit (255) exceeded.");
                return s + ParallelScopeUnit;
            });
        }
    }

    internal void ExitParallelReadScope()
    {
        lock (_sync)
        {
            AtomicTransformState(static s => GetParallelScopes(s) > 0 ? s - ParallelScopeUnit : s);
        }
    }

    /// <summary>只读操作租约（ARCH-001）：并行读作用域内允许 N 个并发只读操作；
    /// 作用域外走与 <see cref="Enter"/> 同款的无锁单 CAS 快路径。</summary>
    internal SessionOperationLease EnterReadOnly(object? owner = null)
    {
        if (owner is not null && CanFastReenterOwner(owner))
            return default;

        // 作用域外、无事务流、空闲时与 Enter() 等价，单 CAS 零锁进入
        if (owner is null
            && _currentTransactionOwner.Value is null
            && Interlocked.CompareExchange(ref _packedState, ActiveBit, 0) == 0)
            return CompleteFastEnter();

        lock (_sync)
        {
            return EnterReadOnlyLocked(owner);
        }
    }

    private SessionOperationLease EnterReadOnlyLocked(object? owner)
    {
        while (true)
        {
            int current = Volatile.Read(ref _packedState);
            ThrowIfEnterBlocked(current, ownedOperation: false);
            if (GetParallelScopes(current) == 0)
                return EnterLocked(owner);
            if (owner is not null && _readLeaseDepth.Value > 0)
                return default;
            if ((current & (ActiveBit | HasTxFlowBit)) != 0 || _transactionOwner is not null)
            {
                throw new InvalidOperationException(
                    "DataSession already has an active database operation.");
            }
            if (GetReadLeases(current) >= MaxParallelReads)
            {
                throw new InvalidOperationException(
                    $"Parallel read lease limit ({MaxParallelReads}) reached for this DataSession.");
            }
            if (Interlocked.CompareExchange(ref _packedState, current + ReadLeaseUnit, current) != current)
                continue;
            _readLeaseDepth.Value = 1;
            // 首次并行读返回非空 owner：外层执行体把该 owner 传给内层重入，
            // 内层即可凭异步流深度复用同一逻辑租约，不重复占用 MaxParallelReads 名额。
            object leaseOwner = owner ?? this;
            return new SessionOperationLease(this, leaseOwner, readOnly: true);
        }
    }

    private void ExitReadOnly()
    {
        TaskCompletionSource? drained;
        lock (_sync)
        {
            _readLeaseDepth.Value = 0;
            int prev = AtomicTransformState(static s => GetReadLeases(s) > 0 ? s - ReadLeaseUnit : s);
            int remaining = GetReadLeases(prev) > 0 ? GetReadLeases(prev) - 1 : 0;
            drained = remaining == 0 ? _readLeasesDrained : null;
            if (drained is not null) _readLeasesDrained = null;
        }
        drained?.TrySetResult();
    }

    internal SessionOperationLease EnterTransactionOperation()
    {
        lock (_sync)
        {
            while (true)
            {
                int current = Volatile.Read(ref _packedState);
                ObjectDisposedException.ThrowIf(GetLifecycle(current) == LifecycleDisposed, this);
                if (!IsCurrentTransactionFlowLocked())
                {
                    throw new InvalidOperationException(
                        "EnterTransactionOperation requires an active transaction flow owned by the current asynchronous flow.");
                }
                if ((current & ActiveBit) != 0 || GetReadLeases(current) > 0)
                {
                    throw new InvalidOperationException(
                        "DataSession already has an active database operation.");
                }
                if (Interlocked.CompareExchange(ref _packedState, current | ActiveBit, current) != current)
                    continue;

                _activeOperationOwner = this;
                if (!ReferenceEquals(_currentOperationOwner.Value, _activeOperationOwner))
                    _currentOperationOwner.Value = _activeOperationOwner;
                CompletedOps++;
                _activeOperation = null;
                return new SessionOperationLease(this, _activeOperationOwner);
            }
        }
    }

    /// <summary>step16-P1（2026-10-04）：在调用方异步流上预先登记操作归属标记。
    /// <para><b>为什么需要预热</b>：async 方法体内写 AsyncLocal 的值不跨该调用持久——每次
    /// async 方法（如 UpdateCoreAsync）内的 Enter 写都会 COW 一次新 ExecutionContext
    /// （~72B/次：EC 48B + OneElementAsyncLocalValueMap 24B），即使带同值守卫（探针 ①e/①g
    /// 实测 +72B/行）。写发生在<b>非 async 的公共入口</b>（调用方 EC）时值持久，且随 EC
    /// 流动进 async 体的 Enter 守卫（①h 实测 0 增量）。</para>
    /// <para><b>门禁（防 EC 链累积）</b>：调用方须先查 <see cref="CompletedOps"/> ≥2——每操作
    /// 新会话形态（PerfHub 器材）若无条件预热，N 个会话各自的 AsyncLocal 实例会在同一
    /// 调用方 EC 的不可变 map 链上累积，COW 成本随链长线性放大（探针 ③ 形态实测
    /// 2459→10309 B/行）。仅"本会话已完成过多次操作"后预热，新会话首调永不预热，
    /// 链上至多一个本会话节点。</para>
    /// <para><b>门槛 1→2（深挖轮 2026-10-14）</b>：原 ≥1 门禁有一个旁路——会话首操作是
    /// <c>BeginTransactionAsync</c>（或 Savepoint 族）这类<b>生命周期操作</b>时，其 Enter 在
    /// async 体内被包含地置位标志，而随后的标准操作（InsertAsync 等）的非 async 包装壳看到
    /// 标志即预热，把<b>新会话的新 AsyncLocal 键</b>写进调用方长活 EC——per-op 会话 +
    /// 事务形态每事务净增一个键，长循环 O(N²)（探针 Bisect：A 空事务/C 复用会话/D 纯插入
    /// 全平 1.4~3.7KB，B 完整形态 96924 B/op ≈ N×32B 精确二次型签名）。门槛提高到 ≥2：
    /// per-op 形态（含事务共 ≤2 个操作）结构上永不预热；长会话仅第 1~2 个操作各付一次
    /// 72B 的包含式 Enter 写，第 3 个操作起照常预热（同键值替换，O(1)）。</para>
    /// <para><b>语义零变化</b>：IsCurrentOperationScope 是 <c>_isActive &amp;&amp; owner匹配</c>
    /// 的与逻辑——预热只影响槽值，操作未 Enter 时 _isActive=false 照样判 false；槽值与
    /// Enter 会写的值恒同（this）；Exit 本就不清槽（v4.5）。无锁调用：AsyncLocal 写本身
    /// 线程/流安全，且不读任何共享字段。</para>
    /// <para><b>S2：同值守卫</b>——原实现每次公共入口调用都无条件写 AsyncLocal，长会话/
    /// 事务循环即使值已是 this 仍付一次 EC COW。值与 this 相等时跳过写入；Enter 的同值
    /// 守卫（<see cref="Enter"/> 内）是同一先例。per-op 会话仍受门槛保护，不预热。</para></summary>
    internal void PrewarmCurrentOperationOwner()
    {
        // 会话级短路：预热成功后槽值在调用方 EC 中持久流动，后续操作无需再读 AsyncLocal
        //（每次读也是 EC map 查询）。池化会话在 Unpark 复位，使新租期重新预热一次。
        if (_prewarmed) return;
        if (!ReferenceEquals(_currentOperationOwner.Value, this))
            _currentOperationOwner.Value = this;
        _prewarmed = true;
    }

    /// <summary>本次租期/会话生命周期内是否已成功预热（见 <see cref="PrewarmCurrentOperationOwner"/>）。</summary>
    private bool _prewarmed;

    /// <summary>step16-P1（门槛 2 版，深挖轮 2026-10-14）：本会话已完成的操作数（Enter/
    /// EnterTransactionOperation 走到写槽段即递增，锁内）。公共入口据此决定是否预热
    /// （≥<see cref="PrewarmThreshold"/> 才预热）——见 <see cref="PrewarmCurrentOperationOwner"/> 的门禁说明。</summary>
    internal int CompletedOps;

    /// <summary>预热门槛（深挖轮 2026-10-14 由 1 提高到 2）：会话完成操作数达到此值后，
    /// 公共入口的非 async 包装壳才做持久预热写。per-op 会话形态（含"Begin+单操作+Commit"
    /// 的事务形态，共 2 个操作）结构上永不达标；长会话第 3 个操作起进入预热稳态。
    /// 依据与二次型签名见 <see cref="PrewarmCurrentOperationOwner"/> 的门槛 1→2 段。</summary>
    internal const int PrewarmThreshold = 2;

    // ─── 物化容量启发（M4.6，2026-10-31：从 DataSession 移入，LINQ 与直查族共享；
    //     2026-11-01 改内联单槽 + 惰性字典）──
    // 每操作一会话形态下字典建一次、用一次就随会话丢弃（实测每次物化 +1.5 KB，见
    // docs/性能对照分析-优化前后-2026-11-01.md §3.1）。改为先只记一个内联槽：同类型
    // 再次物化直接命中；出现第二种类型才升级为字典，复用会话的收益不变。
    // 代价：会话对象多两个字段（Type 8B + int 4B，对齐后 +16B/会话，BDN 单行项实测 +0.7%），
    // 与每次物化省下的 1.5 KB 相比是两个数量级。
    private Type? _materializedType;
    private int _materializedCount;
    private System.Collections.Concurrent.ConcurrentDictionary<Type, int>? _materializedCapacity;

    /// <summary>容量提示的下限——与「无记录」时的取值一致，也是小结果集与未记录共用的值。</summary>
    private const int MinCapacityHint = 16;

    /// <summary>收缩阈值：当前提示超过本次规模的 4 倍（槽位空置超 75%）即下调到本次规模。
    /// 取 4 而非 2，是为了让行数的正常波动（例如 20 行与 40 行之间）不触发反复改写。</summary>
    private const int ShrinkFactor = 4;

    /// <summary>由「当前提示 + 本次行数」算出下一次应记录的提示（纯函数，内联槽与字典两条
    /// 存储路径共用）。三种结果：上调（本次超过当前）、下调（当前远大于本次）、保持不动
    /// （避免同规模重复查询每次都写一次）。
    /// <para><b>为什么必须能下调</b>（P1-1，2026-11-26）：原实现只上调、且小结果集不记录，
    /// 于是一次 2000 行的查询会把提示永久钉住——同实体后续的单行查询按 2000 分配，实测
    /// 分配从 1.2 KB 涨到 16.7 KB，且池化会话跨租期保留该记录。按查询形状分键不能解决
    /// 该问题（同一形状的行数方差可以很大，例如 <c>WHERE status = @p0</c>），故判据放在
    /// 「本次行数相对当前提示」上，与形状无关。</para></summary>
    private static int NextCapacityHint(int current, int target)
    {
        if (target > current)
            return target;
        int floor = Math.Max(target, MinCapacityHint);
        return current > floor * ShrinkFactor ? floor : current;
    }

    /// <summary>P1（2026-12-15）：列表终结方式共用的无分配容量决策——存在明确 Take 上界时
    /// 按 min(take, 4096) 预分配（与普通列表路径一致）；无确切上界时才读取会话历史提示。</summary>
    internal int ResolveMaterializedCapacity<T>(int? take) where T : class
        => take is { } bound
            ? Math.Min(bound, SqlLimits.MaxMaterializedCapacityHint)
            : GetMaterializedCapacity<T>();

    /// <summary>取会话内上次同实体物化行数（无记录 16）。</summary>
    internal int GetMaterializedCapacity<T>() where T : class
    {
        System.Collections.Concurrent.ConcurrentDictionary<Type, int>? dict = _materializedCapacity;
        if (dict is not null && dict.TryGetValue(typeof(T), out int cap))
            return cap;
        return ReferenceEquals(Volatile.Read(ref _materializedType), typeof(T))
            ? _materializedCount
            : MinCapacityHint;
    }

    /// <summary>记录物化行数并按需上调/下调容量提示（上界内 hint）。同值不写，避免同规模
    /// 重复查询每次付一条字典写。内联槽路径零分配：先写值再发布类型，读侧先读类型。
    /// <para>下调规则见 <see cref="NextCapacityHint"/>；首次记录时与默认取值（16）相同的规模
    /// 不占内联槽，保持「小查询零写入」的既有成本。</para></summary>
    internal void RecordMaterializedCount<T>(int count) where T : class
    {
        int target = Math.Clamp(count, MinCapacityHint, SqlLimits.MaxMaterializedCapacityHint);
        Type type = typeof(T);

        System.Collections.Concurrent.ConcurrentDictionary<Type, int>? dict = _materializedCapacity;
        if (dict is not null)
        {
            int previous = dict.TryGetValue(type, out int stored) ? stored : MinCapacityHint;
            int next = NextCapacityHint(previous, target);
            if (next != previous)
                dict[type] = next;
            return;
        }

        Type? inlineType = Volatile.Read(ref _materializedType);
        if (inlineType is null)
        {
            if (target == MinCapacityHint)
                return;
            _materializedCount = target;
            Volatile.Write(ref _materializedType, type);
            return;
        }
        if (ReferenceEquals(inlineType, type))
        {
            int next = NextCapacityHint(_materializedCount, target);
            if (next != _materializedCount)
                _materializedCount = next;
            return;
        }

        // 第二种类型：升级为字典并把内联项迁入；并发升级时并入胜出的字典（丢提示无害）。
        int inlineCount = _materializedCount;
        var created = new System.Collections.Concurrent.ConcurrentDictionary<Type, int>
        {
            [type] = target,
            [inlineType] = inlineCount
        };
        Interlocked.CompareExchange(ref _materializedType, null, inlineType);
        System.Collections.Concurrent.ConcurrentDictionary<Type, int> live =
            Interlocked.CompareExchange(ref _materializedCapacity, created, null) ?? created;
        if (!ReferenceEquals(live, created))
        {
            live[type] = target;
            live.TryAdd(inlineType, inlineCount);
        }
    }

    /// <summary>进入事务流（T1/T2）：每次创建独立 <see cref="TransactionContext"/> 作为所有权
    /// 身份，并把当前异步流之前的值存入上下文供退出时恢复。被拒时不产生任何上下文。</summary>
    internal TransactionContext EnterTransactionFlow(bool defersPostCommitActions = false)
    {
        lock (_sync)
        {
            while (true)
            {
                int current = Volatile.Read(ref _packedState);
                ObjectDisposedException.ThrowIf(GetLifecycle(current) != LifecycleActive, this);
                if ((current & ActiveBit) != 0)
                {
                    throw new InvalidOperationException(
                        "DataSession already has an active database operation.");
                }
                if (GetReadLeases(current) > 0)
                {
                    throw new InvalidOperationException(
                        "DataSession has in-flight parallel read leases; " +
                        "complete them before starting a transaction.");
                }
                if ((current & HasTxFlowBit) != 0 || _transactionOwner is not null)
                {
                    throw new InvalidOperationException(
                        ReferenceEquals(_transactionOwner, _currentTransactionOwner.Value)
                            ? "DataSession does not support nested transactions."
                            : "The active transaction belongs to another asynchronous flow.");
                }
                if (_currentTransactionOwner.Value is not null)
                {
                    throw new InvalidOperationException(
                        "The transaction associated with the current asynchronous flow has already completed.");
                }
                if (Interlocked.CompareExchange(ref _packedState, current | HasTxFlowBit, current) != current)
                    continue;

                var context = new TransactionContext(
                    _currentTransactionOwner.Value, defersPostCommitActions);
                Volatile.Write(ref _transactionOwner, context);
                Volatile.Write(ref _transactionScope, context);
                _currentTransactionOwner.Value = context;
                _transactionCompleting = false;
                return context;
            }
        }
    }

    /// <summary>Bulk 自开事务作用域（T1/T3）：调用方已持有操作租约，不等同于事务流所有权，
    /// 只为回填与版本日志提供归属上下文。仅在无活动事务流的自开事务分支使用。</summary>
    internal TransactionContext EnterLocalTransactionScope(bool defersPostCommitActions)
    {
        var context = new TransactionContext(previousOwner: null, defersPostCommitActions);
        Volatile.Write(ref _transactionScope, context);
        return context;
    }

    /// <summary>结束 Bulk 自开事务作用域——清空归属并令上下文失效。</summary>
    internal void ExitLocalTransactionScope(TransactionContext context)
    {
        context.Active = false;
        if (ReferenceEquals(Volatile.Read(ref _transactionScope), context))
            Volatile.Write(ref _transactionScope, null);
    }

    /// <summary>登记事务流结束时要释放的资源。
    /// <para><b>ITM-829（r23 实修）</b>：无活动事务流时为 no-op <b>契约</b>（调用方资源自身
    /// 管理生命周期，如无事务时的 GridReader）；但存在事务流而登记被拒的三种异常形态
    /// （流属于他人/流已退出/流正在收口）原为静默不注册——调用方以为已纳管而资源永不
    /// 被释放，现响亮失败。</para></summary>
    internal void RegisterTransactionResource(IAsyncDisposable resource)
    {
        lock (_sync)
        {
            if (_transactionOwner is null)
                return;   // 无事务流：契约性 no-op（见 doc）
            if (!ReferenceEquals(
                    _transactionOwner, _currentTransactionOwner.Value))
            {
                // ITM-829：流属于其他异步流——原静默跳过
                throw new InvalidOperationException(
                    "The active transaction belongs to another asynchronous flow.");
            }
            if (_transactionCompleting)
            {
                throw new InvalidOperationException(
                    "The active transaction flow is completing.");
            }
            (_transactionResources ??= []).Add(resource);
        }
    }

    internal async ValueTask DisposeTransactionResourcesAsync(
        Exception? primaryException)
    {
        List<IAsyncDisposable>? resources;
        lock (_sync)
        {
            _transactionCompleting = true;
            resources = _transactionResources;
            _transactionResources = null;
        }

        Exception? cleanupException = null;
        if (resources is not null)
            cleanupException = await DisposeAllPreservingAsync(resources).ConfigureAwait(false);

        cleanupException = await WaitForActiveOperationPreservingAsync(cleanupException).ConfigureAwait(false);

        if (cleanupException is null) return;
        if (primaryException is null) throw cleanupException;
        primaryException.Data["PalORM.TransactionResourceCleanupException"] =
            cleanupException;
    }

    /// <summary>F22（2026-12-04，P2-14）：轻量排空——只取走并释放事务资源，不置
    /// <c>_transactionCompleting</c>、不等待在飞操作（那两项属于 EnterTransactionFlow/
    /// ExitTransactionFlow 的生命周期，非事务流路径使用会让标记永久滞留、后续操作全部
    /// 报"transaction flow is completing"）。供 RunInTransactionScopeAsync 的收口使用。</summary>
    internal async ValueTask DrainTransactionResourcesAsync(Exception? primaryException)
    {
        List<IAsyncDisposable>? resources;
        lock (_sync)
        {
            resources = _transactionResources;
            _transactionResources = null;
        }
        if (resources is null)
            return;
        Exception? cleanupException = await DisposeAllPreservingAsync(resources).ConfigureAwait(false);
        if (cleanupException is null)
            return;
        if (primaryException is null)
            throw cleanupException;
        primaryException.Data["PalORM.TransactionResourceCleanupException"] = cleanupException;
    }

    /// <summary>顺序释放全部事务资源，首异常保留为主异常，后续异常挂 Data 不丢弃
    /// （与 GridReader 清理约定一致）。</summary>
    private static async ValueTask<Exception?> DisposeAllPreservingAsync(
        List<IAsyncDisposable> resources)
    {
        Exception? cleanupException = null;
        foreach (IAsyncDisposable resource in resources)
        {
            try { await resource.DisposeAsync().ConfigureAwait(false); }
            catch (Exception exception)
            {
                if (cleanupException is null) cleanupException = exception;
                else AttachCleanupException(cleanupException, exception);
            }
        }
        return cleanupException;
    }

    /// <summary>等待活动操作完成的有界等待--ITM-570：与 DisposeAsync 对称--
    /// WithTransaction 回调内被放弃的枚举器租约（只走 EnterOperation，不注册为事务资源）
    /// 会让此等待永久挂起，事务收口死锁。</summary>
    private async ValueTask<Exception?> WaitForActiveOperationPreservingAsync(Exception? cleanupException)
    {
        if ((Volatile.Read(ref _packedState) & ActiveBit) == 0)
            return cleanupException;
        Task activeOperation;
        lock (_sync)
        {
            if ((Volatile.Read(ref _packedState) & ActiveBit) != 0)
            {
                _activeOperation ??= new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                AtomicTransformState(static s => (s & ActiveBit) != 0 ? (s | HasWaiterBit) : s);
                // 再次确认：若 Exit 在置 HasWaiterBit 前已完成，清空 waiter 位并立即返回
                if ((Volatile.Read(ref _packedState) & ActiveBit) == 0)
                {
                    AtomicTransformState(static s => s & ~HasWaiterBit);
                    _activeOperation = null;
                }
            }
            activeOperation = _activeOperation?.Task ?? Task.CompletedTask;
        }

        // ITM-629 同型面：单读入局部（评审 2026-09-02 起为防御习惯——实例值在首个操作前固定）
        TimeSpan waitTimeout = DisposeWaitTimeout;
        try
        {
            await activeOperation.WaitAsync(waitTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException timeoutException)
        {
            var hangException = new InvalidOperationException(
                $"Transaction completion timed out after {waitTimeout} waiting for an active operation. " +
                "A likely cause is an abandoned QueryAsyncEnumerable enumerator inside the transaction callback; " +
                "always consume it with 'await foreach' or dispose the enumerator explicitly.",
                timeoutException);
            if (cleanupException is null) cleanupException = hangException;
            else AttachCleanupException(cleanupException, hangException);
        }
        return cleanupException;
    }

    internal void ExitTransactionFlow(object owner)
    {
        TaskCompletionSource? completion = null;
        TransactionContext? exiting = null;
        lock (_sync)
        {
            if (ReferenceEquals(_transactionOwner, owner))
            {
                exiting = _transactionOwner;
                exiting.Active = false;
                Volatile.Write(ref _transactionOwner, null);
                if (ReferenceEquals(Volatile.Read(ref _transactionScope), exiting))
                    Volatile.Write(ref _transactionScope, null);
                AtomicTransformState(static s => s & ~HasTxFlowBit);
                _transactionResources = null;
                _transactionCompleting = false;
                completion = _activeTransaction;
                _activeTransaction = null;
            }
        }
        if (exiting is not null)
            _currentTransactionOwner.Value = exiting.PreviousOwner;
        completion?.TrySetResult();
    }

    /// <summary>当前异步流是否处于本会话的操作作用域内——单活动操作（ActiveBit + owner 匹配）
    /// 或并行读租约（<b>F06，2026-12-04，P2-17</b>）。
    /// <para><b>为什么读租约也要算</b>：<see cref="DataSession{TProvider}.DisposeAsync"/> 依此
    /// 拒绝"在作用域内释放会话"。读租约不写 <c>_activeOperationOwner</c>，原实现只看 ActiveBit——
    /// 作用域内 Dispose 不进拒绝分支，转而进入 slow dispose 等待在飞读租约（等待自己持有的
    /// 租约排空，必然超时），表现为延迟而非明确错误。判据用当前流自己的
    /// <c>_readLeaseDepth</c>：租约 by-flow 归属，别流的在飞读不应阻止本流 Dispose 的
    /// "作用域内"判定（那种情况交给 slow dispose 等待是正确的）。</para></summary>
    internal bool IsCurrentOperationScope
    {
        get
        {
            lock (_sync)
            {
                int packed = Volatile.Read(ref _packedState);
                if ((packed & ActiveBit) != 0
                    && _activeOperationOwner is not null
                    && ReferenceEquals(_activeOperationOwner, _currentOperationOwner.Value))
                {
                    return true;
                }
                return GetReadLeases(packed) > 0 && _readLeaseDepth.Value > 0;
            }
        }
    }

    internal bool IsCurrentTransactionFlow
    {
        get
        {
            lock (_sync)
            {
                return IsCurrentTransactionFlowLocked();
            }
        }
    }

    internal void EnsureAvailable()
    {
        if (GetLifecycle(Volatile.Read(ref _packedState)) == LifecycleActive)
            return;
        lock (_sync)
        {
            int lifecycle = GetLifecycle(Volatile.Read(ref _packedState));
            bool currentTransaction = IsCurrentTransactionFlowLocked();
            ObjectDisposedException.ThrowIf(
                lifecycle is LifecycleDisposed or LifecycleParked
                || (lifecycle == LifecycleDisposing && !currentTransaction), this);
        }
    }

    /// <summary>事务存活性探测（R4/T1，v5.6.0）：Npgsql 的 Connection 取值在已释放事务上抛
    /// ObjectDisposedException（Microsoft.Data.Sqlite 返回 null 不抛）——所有
    /// 「Connection == null 即已终结」的判定统一走本方法，把已释放事务跨驱动一致地
    /// 视同 Connection=null，使各判定分支的设计语义（静默清理/响亮失败/还原空值）
    /// 完整触发而非被驱动异常抢先崩溃。锁外只读探测，无并发面。</summary>
    internal static bool IsTransactionAlive(DbTransaction? transaction)
    {
        if (transaction is null) return false;
        try
        {
            return transaction.Connection is not null;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    /// <summary>T1（2026-12-15）：当前事务作用域是否由 PalORM 持有提交权并延迟回填。
    /// 回填列表挂在 <see cref="TransactionContext"/> 上而非会话级字段——嵌套事务被拒时
    /// 内层不持有上下文，无法改动外层状态。外部事务（提交权在调用方）不设上下文，保持立即回填。</summary>
    internal bool DefersPostCommitActions
    {
        get
        {
            TransactionContext? scope = Volatile.Read(ref _transactionScope);
            return scope is not null && scope.Active && scope.DefersPostCommitActions;
        }
    }

    /// <summary>登记"提交成功后回放"的生成 ID 回填；返回 false 表示当前不在可延迟的自有事务中，
    /// 调用方应立即回填。</summary>
    internal bool TryAddPostCommitBackfill(Action<object, long> backfill, object entity, long id)
    {
        TransactionContext? scope = Volatile.Read(ref _transactionScope);
        if (scope is null || !scope.Active || !scope.DefersPostCommitActions)
            return false;
        scope.AddBackfill(backfill, entity, id);
        return true;
    }

    /// <summary>测试/内部直接登记回填（不检查 Defers 标志，要求存在活动事务作用域）。</summary>
    internal void AddPostCommitBackfill(Action<object, long> backfill, object entity, long id)
    {
        TransactionContext? scope = Volatile.Read(ref _transactionScope);
        if (scope is null || !scope.Active)
            throw new InvalidOperationException("No active transaction scope for post-commit backfill.");
        scope.AddBackfill(backfill, entity, id);
    }

    /// <summary>T3（2026-12-15）：事务内实体版本递增的统一入口——自有事务中记录回滚日志后
    /// 立即递增；非事务/外部事务保持原立即递增语义（外部事务回滚后需调用方重查，契约明示）。
    /// 返回 false 表示未走日志路径，调用方需自行执行 <paramref name="increment"/>。</summary>
    internal bool TryIncrementVersionTracked(
        object entity, Func<object, long>? read, Action<object, long>? write, Action<object> increment)
    {
        TransactionContext? scope = Volatile.Read(ref _transactionScope);
        if (scope is null || !scope.Active || !scope.DefersPostCommitActions
            || read is null || write is null)
        {
            return false;
        }
        scope.IncrementVersionTracked(entity, read, write, increment);
        return true;
    }

    /// <summary>是否存在可用事务——不抛异常的查询形式（API-002，2026-09-22）。
    /// <see cref="GetActiveTransaction"/> 在"外部设入的事务被外部释放"时响亮抛异常（ITM-640/767），
    /// 那是给<b>执行路径</b>的保护；而"当前有没有可用事务"这一事实查询（如
    /// <c>DataSession.IsInTransaction</c>、咨询锁前置检查）若跟着抛，调用方会拿到与自身语义
    /// 无关的 ITM-640 异常。判定与 GetActiveTransaction 一致，仅把该分支折叠为 false；
    /// 且本查询只读，不触发 GetActiveTransaction 的静默清理副作用。</summary>
    internal bool HasUsableTransaction
    {
        get
        {
            lock (_sync)
            {
                return IsTransactionAlive(_transaction);
            }
        }
    }

    internal DbTransaction? GetActiveTransaction()
    {
        // 无事务热路径：两个字段都是 null（绝大多数单行 CRUD）时直接返回，不入锁。
        // B07（2026-12-04，P2-11）：存活事务同样免锁返回——事务内逐行写的每次调用都进
        // _sync 是纯开销；IsTransactionAlive 是单属性读（try/catch ODE），无副作用。
        // 失效分支（外部释放的事务）仍走锁，保持 ITM-640 的静默清理与响亮抛错语义。
        DbTransaction? liveTransaction = Volatile.Read(ref _transaction);
        if (liveTransaction is null
            && Volatile.Read(ref _transactionOperationOwner) is null)
        {
            return null;
        }
        if (liveTransaction is not null && IsTransactionAlive(liveTransaction))
            return liveTransaction;
        lock (_sync)
        {
            if (IsTransactionAlive(_transaction))
                return _transaction;
            // ITM-640：外部 UseTransaction 设入的事务被外部 Dispose（Connection 置空）——
            // 静默降级为自动提交会让"我设了事务"的调用方数据脱离事务写入。响亮失败，
            // 与 ITM-596（设置时拒绝已释放事务）、ITM-524（QueryBuilder 绑定事务失效）同策略；
            // 逃生门：UseTransaction(null) 显式清场后恢复自动提交。
            // 内部事务残留（手动 begin→commit→dispose）走下方静默清理，正常流程不受影响。
            // ITM-767(r21)：失效状态**不清除**——原实现在抛出前清 _transaction/_externalTransaction，
            // 第一次命令抛出后第二次起静默返回 null（自动提交），"响亮失败"只有一次性，
            // 后续写操作照旧脱离事务。保留失效标记使每次 GetActiveTransaction 都抛，
            // 直至调用方 UseTransaction(null) 显式清场或重新赋活事务。
            if (_transaction is not null && _externalTransaction)
            {
                throw new InvalidOperationException(
                    "The transaction assigned via UseTransaction has been disposed externally " +
                    "(its Connection is null); commands would silently execute outside " +
                    "the intended transaction. Assign a live transaction via UseTransaction, " +
                    "or call UseTransaction(null) to clear explicitly.");
            }
            _transaction = null;
            _transactionOperationOwner = null;
            return null;
        }
    }

    internal void UseTransaction(DbTransaction? transaction)
    {
        lock (_sync)
        {
            int current = Volatile.Read(ref _packedState);
            ObjectDisposedException.ThrowIf(GetLifecycle(current) != LifecycleActive, this);
            if ((current & (ActiveBit | HasTxFlowBit)) != 0 || _transactionOwner is not null || GetReadLeases(current) > 0)
            {
                throw new InvalidOperationException(
                    "DataSession already has an active database operation or transaction flow.");
            }
            if (transaction is not null && !IsTransactionAlive(transaction))
                throw new ArgumentException(
                    "Cannot use a disposed transaction (its Connection is null). " +
                    "Pass a transaction from an open DbConnection, or null to clear.",
                    nameof(transaction));
            _transaction = transaction;
            _transactionOperationOwner = null;
            _externalTransaction = transaction is not null;
        }
    }

    internal void PublishTransaction(
        DbTransaction transaction,
        object? operationOwner)
    {
        lock (_sync)
        {
            int lifecycle = GetLifecycle(Volatile.Read(ref _packedState));
            bool ownedOperation = operationOwner is not null
                && ReferenceEquals(operationOwner, _activeOperationOwner);
            bool currentTransaction = IsCurrentTransactionFlowLocked();
            ObjectDisposedException.ThrowIf(
                lifecycle is LifecycleDisposed or LifecycleParked
                || (lifecycle == LifecycleDisposing && !ownedOperation && !currentTransaction),
                this);
            // P1-6（2026-12-05）：手动 Begin 也必须与并行读作用域互斥；作用域内的读走池连接，
            // 事务内写走主连接，两者不一致。
            if (GetParallelScopes(Volatile.Read(ref _packedState)) > 0)
            {
                throw new InvalidOperationException(
                    "Cannot begin a transaction inside a parallel read scope; complete the scope first.");
            }
            _externalTransaction = false;
            _transaction = transaction;
            _transactionOperationOwner = ownedOperation ? operationOwner : null;
        }
    }

    internal void RestoreTransaction(
        DbTransaction transaction,
        DbTransaction? previousTransaction)
    {
        lock (_sync)
        {
            if (ReferenceEquals(_transaction, transaction))
            {
                // 还原目标恒为内部事务或空（见字段说明）——外部性标记复位为内部语义。
                // ITM-640：若未来允许 WithTransaction 包裹外部事务，此处须同步还原其
                // 外部性判定，否则收口后外部事务失效会退回静默降级。
                _transaction = IsTransactionAlive(previousTransaction)
                    ? previousTransaction
                    : null;
                _externalTransaction = false;
                _transactionOperationOwner = null;
            }
        }
    }

    internal ValueTask DisposeAsync(Func<Task> disposeCore, bool allowFastPath = false)
    {
        Task? pendingTask;
        bool runFastDispose;
        lock (_sync)
        {
            runFastDispose = TryStartDisposeLocked(disposeCore, allowFastPath, out pendingTask);
        }

        if (pendingTask is not null)
            return new ValueTask(pendingTask);
        return runFastDispose
            ? RunFastDisposeOutsideLock(disposeCore)
            : ValueTask.CompletedTask;
    }

    private bool TryStartDisposeLocked(
        Func<Task> disposeCore, bool allowFastPath, out Task? pendingTask)
    {
        if (_disposeTask is not null)
        {
            pendingTask = _disposeTask;
            return false;
        }
        if (_fastDisposeRunning)
        {
            _fastDisposeReady ??= new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            pendingTask = _fastDisposeReady.Task;
            return false;
        }

        ThrowIfExplicitTransactionBlocksDispose();

        int before = AtomicTransformState(static s => (s & ~LifecycleMask) | LifecycleDisposing);
        bool hasActiveOp = (before & ActiveBit) != 0;
        bool hasTxFlow = (before & HasTxFlowBit) != 0 || _transactionOwner is not null;
        bool hasReadLeases = GetReadLeases(before) > 0;

        if (allowFastPath && !hasActiveOp && !hasTxFlow && !hasReadLeases)
        {
            // H3（2026-12-03）：锁内仅抢占释放权，退出 lock (_sync) 后再调用 disposeCore()
            _fastDisposeRunning = true;
            pendingTask = null;
            return true;
        }

        pendingTask = StartSlowDisposeLocked(disposeCore, hasActiveOp, hasTxFlow, hasReadLeases);
        return false;
    }

    private void ThrowIfExplicitTransactionBlocksDispose()
    {
        bool operationOwnsTransaction =
            _transactionOperationOwner is not null
            && ReferenceEquals(_transactionOperationOwner, _activeOperationOwner);
        if (IsTransactionAlive(_transaction)
            && _transactionOwner is null
            && !operationOwnsTransaction)
        {
            throw new InvalidOperationException(
                "Complete or dispose the active transaction before disposing DataSession.");
        }
    }

    private Task StartSlowDisposeLocked(
        Func<Task> disposeCore, bool hasActiveOp, bool hasTxFlow, bool hasReadLeases)
    {
        if (hasActiveOp)
            ArmActiveOperationWaiterLocked();
        if (hasTxFlow && _activeTransaction is null)
            _activeTransaction = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (hasReadLeases && _readLeasesDrained is null)
            _readLeasesDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task activeOperation = _activeOperation?.Task ?? Task.CompletedTask;
        Task activeTransaction = _activeTransaction?.Task ?? Task.CompletedTask;
        Task readLeases = _readLeasesDrained?.Task ?? Task.CompletedTask;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _disposeTask = completion.Task;
        _ = DisposeAndCompleteAsync(activeOperation, activeTransaction, readLeases, disposeCore, completion);
        return completion.Task;
    }

    private void ArmActiveOperationWaiterLocked()
    {
        _activeOperation ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AtomicTransformState(static s => (s & ActiveBit) != 0 ? (s | HasWaiterBit) : s);
        if ((Volatile.Read(ref _packedState) & ActiveBit) == 0)
        {
            AtomicTransformState(static s => s & ~HasWaiterBit);
            _activeOperation = null;
        }
    }

    /// <summary>H3：锁外启动快路径 disposeCore()，避免持 _sync 嵌套获取连接池或驱动锁。</summary>
    private ValueTask RunFastDisposeOutsideLock(Func<Task> disposeCore)
    {
        Task coreTask;
        try
        {
            coreTask = disposeCore();
        }
        catch (Exception exception)
        {
            CompleteFastDisposeState(Task.FromException(exception), exception);
            return ValueTask.FromException(exception);
        }

        if (coreTask.IsCompleted)
        {
            CompleteFastDisposeState(coreTask, coreTask.IsFaulted ? coreTask.Exception.InnerException : null);
            return new ValueTask(coreTask);
        }

        lock (_sync)
        {
            _disposeTask = coreTask;
        }
        _ = coreTask.ContinueWith(
            static (t, state) =>
            {
                var opState = (SessionOperationState)state!;
                opState.CompleteFastDisposeState(t, t.IsFaulted ? t.Exception.InnerException : null);
            },
            this, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return new ValueTask(coreTask);
    }

    private void CompleteFastDisposeState(Task finalTask, Exception? failure)
    {
        TaskCompletionSource? waiting;
        lock (_sync)
        {
            _disposeTask = finalTask;
            _fastDisposeRunning = false;
            SetLifecycleAtomic(LifecycleDisposed);
            waiting = _fastDisposeReady;
            _fastDisposeReady = null;
        }
        if (waiting is not null)
        {
            if (failure is not null) waiting.TrySetException(failure);
            else waiting.TrySetResult();
        }
    }

    private async Task DisposeAndCompleteAsync(
        Task activeOperation,
        Task activeTransaction,
        Task readLeases,
        Func<Task> disposeCore,
        TaskCompletionSource completion)
    {
        TimeSpan disposeWaitTimeout = DisposeWaitTimeout;
        Exception? primaryException = null;
        if (!activeOperation.IsCompleted || !activeTransaction.IsCompleted || !readLeases.IsCompleted)
        {
            try
            {
                await Task.WhenAll(activeOperation, activeTransaction, readLeases)
                    .WaitAsync(disposeWaitTimeout).ConfigureAwait(false);
            }
            catch (TimeoutException timeoutException)
            {
                primaryException = new InvalidOperationException(
                    $"DataSession dispose timed out after {disposeWaitTimeout} waiting for an active operation. " +
                    "A likely cause is an abandoned QueryAsyncEnumerable enumerator that was never disposed, " +
                    "or an unfinished query inside a parallel-read scope; " +
                    "always consume enumerators with 'await foreach' and dispose scopes explicitly.",
                    timeoutException);
            }
        }

        try
        {
            await disposeCore().ConfigureAwait(false);
        }
        catch (Exception cleanupException)
        {
            if (primaryException is null)
                primaryException = cleanupException;
            else
                primaryException.Data["PalORM.DisposeTimeoutCleanupException"] = cleanupException;
        }

        lock (_sync) SetLifecycleAtomic(LifecycleDisposed);
        if (primaryException is not null)
            completion.TrySetException(primaryException);
        else
            completion.TrySetResult();
    }

    /// <summary>C6 / OPT-2（2026-12-03）：热路径单条 CAS 释放 ActiveBit（零锁）；
    /// 仅当存在等待者（HasWaiterBit）或非零并发位时回落锁路径唤醒 TCS。
    /// <para><b>PT-2（2026-12-03）</b>：快路径按位 CAS 的保留集加入 HasTxFlowBit——事务流内
    /// 逐行操作（TxHundredInserts/TxRollback 等）此前因 HasTxFlowBit 常驻而每行必经锁路径。
    /// HasTxFlowBit 不参与 Exit 语义（事务收口由 <see cref="ExitTransactionFlow"/> 完成），
    /// 原位保留即可；等待者、读租约、并行作用域与生命周期迁移仍交慢路径（TCS 唤醒与收口不可跳过）。</para></summary>
    private void Exit(object owner)
    {
        if (ReferenceEquals(Volatile.Read(ref _activeOperationOwner), owner))
        {
            // 先清空 owner 引用再释放 ActiveBit，避免并发新进入后被旧释放误清空
            _activeOperationOwner = null;
            // 快路径：仅 ActiveBit 与 HasTxFlowBit 可同时存在（无等待者/读租约/并行作用域/
            // 生命周期迁移）时按位 CAS 清 ActiveBit，事务流位原位保留。
            int observed = Volatile.Read(ref _packedState);
            if ((observed & ~(ActiveBit | HasTxFlowBit)) == 0
                && Interlocked.CompareExchange(ref _packedState, observed & ~ActiveBit, observed) == observed)
            {
                return;
            }
            // 慢路径：存在等待者/读租约/并行作用域/释放中，走锁内收口并恢复 owner 校验语义
            TaskCompletionSource? tcs;
            lock (_sync)
            {
                AtomicTransformState(static s => s & ~(ActiveBit | HasWaiterBit));
                tcs = _activeOperation;
                _activeOperation = null;
            }
            tcs?.TrySetResult();
            return;
        }

        TaskCompletionSource? lockedTcs = null;
        lock (_sync)
        {
            if (ReferenceEquals(_activeOperationOwner, owner))
            {
                _activeOperationOwner = null;
                AtomicTransformState(static s => s & ~(ActiveBit | HasWaiterBit));
                lockedTcs = _activeOperation;
                _activeOperation = null;
            }
        }
        lockedTcs?.TrySetResult();
    }

    /// <summary>ITM-830（r23 实修）：清理异常挂 Data 的键名去重——原以 Data.Count 推导索引，
    /// 主异常已带其它键（InfrastructureTimeout/RollbackSkipped 等）时两次清理异常可能算出同名键
    /// 互相覆盖、静默丢一条诊断。空闲后缀探测保证每条清理异常独立可追溯。
    /// S06（2026-12-10）：委托 <see cref="ExceptionBag"/> 单点实现（与 DataSession/GridReader 同源）。</summary>
    private static void AttachCleanupException(Exception primary, Exception cleanup)
        => _ = ExceptionBag.Attach(primary, cleanup);

    internal readonly struct SessionOperationLease : IAsyncDisposable, IDisposable
    {
        // v4.5：删除 _operation(TCS) 字段 -- TCS 延迟创建在 SessionOperationState 内管理
        private readonly SessionOperationState? _state;
        /// <summary>ARCH-001：只读租约（并行读作用域内）——Dispose 走 ExitReadOnly 递减计数，
        /// 不碰 _isActive（独占标志只由独占操作持有）。</summary>
        private readonly bool _readOnly;

        internal SessionOperationLease(
            SessionOperationState state,
            object? owner,
            bool readOnly = false)
        {
            _state = state;
            Owner = owner;
            _readOnly = readOnly;
        }

        internal object? Owner { get; }

        public void Dispose()
        {
            if (_state is null) return;
            if (_readOnly)
            {
                _state.ExitReadOnly();
                return;
            }
            if (Owner is not null)
            {
                _state.Exit(Owner);
            }
        }
        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
