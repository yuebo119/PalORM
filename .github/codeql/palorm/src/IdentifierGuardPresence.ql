/**
 * @name PalORM runtime identifier quoting must validate identifiers
 * @description The runtime QuoteIdentifier implementations in the three providers must call
 *              IdentifierSafety.ThrowIfUnsafe before quoting. Removing the guard reopens
 *              control-character injection (ITM-584 NUL truncation, ITM-593 C0/DEL).
 *              The SourceGen-side SqlGeneration.QuoteIdentifier is intentionally out of scope:
 *              it inlines the same predicate (SourceGen cannot depend on Core) and is covered by
 *              the PALORM043/PALORM045 compile-time diagnostics.
 * @kind problem
 * @id csharp/palorm/identifier-guard-presence
 * @problem.severity error
 * @precision high
 * @tags security
 *       palorm
 *       maintainability
 */

import csharp

from Method m, Namespace ns
where
  m.getName() = "QuoteIdentifier" and
  ns = m.getDeclaringType().getNamespace() and
  (
    ns.getFullName() = "PalORM.MySql" or
    ns.getFullName() = "PalORM.PostgreSql" or
    ns.getFullName() = "PalORM.Sqlite"
  ) and
  not exists(MethodCall call |
    call.getTarget().getUnboundDeclaration().getName() = "ThrowIfUnsafe" and
    call.getEnclosingCallable().getUnboundDeclaration() = m.getUnboundDeclaration()
  )
select m,
  "运行时 QuoteIdentifier 未调用 IdentifierSafety.ThrowIfUnsafe——控制字符防线失效（ITM-584/593）。"
