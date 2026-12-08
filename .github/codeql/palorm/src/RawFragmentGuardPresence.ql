/**
 * @name PalORM raw SQL fragment entry points must keep the control-character guard
 * @description QueryBuilder.Raw and UnsafeWindowOver accept caller-supplied SQL fragments.
 *              Both must reject control characters before the fragment enters the builder
 *              (ITM-584 NUL truncation, ITM-593 C0/DEL). Raw guards inline through
 *              IdentifierSafety.IsControlChar; UnsafeWindowOver delegates to
 *              ThrowIfContainsControlChar, which is also guarded by IsControlChar.
 *              Removing either call makes this query red.
 * @kind problem
 * @id csharp/palorm/raw-fragment-guard-presence
 * @problem.severity error
 * @precision high
 * @tags security
 *       palorm
 *       maintainability
 */

import csharp

from Method m, string guard
where
  m.getDeclaringType().getName().matches("QueryBuilder%") and
  (
    (m.getName() = "Raw" and guard = "IsControlChar") or
    (m.getName() = "UnsafeWindowOver" and guard = "ThrowIfContainsControlChar") or
    (m.getName() = "ThrowIfContainsControlChar" and guard = "IsControlChar")
  ) and
  not exists(MethodCall call |
    call.getTarget().getUnboundDeclaration().getName() = guard and
    call.getEnclosingCallable().getUnboundDeclaration() = m.getUnboundDeclaration()
  )
select m, "SQL 片段入口未调用 " + guard + " 守卫——控制字符防线失效（ITM-584/593）。"
