using System;

namespace Lilith.Spells
{
    /// <summary>
    /// 一次施法派生出的所有攻击共享这一份预算。触发器命中后会再执行一段核心，核心下又能挂触发器，
    /// 不加约束时攻击数会随嵌套层数指数增长。超出预算时只拒绝这次派生，不会改成别的攻击。
    /// </summary>
    public sealed class SpellExecutionBudget
    {
        /// <summary>触发器嵌套的最大深度。</summary>
        public const int MaxPayloadDepth = 4;

        /// <summary>一次施法内触发器执行的总次数。</summary>
        public const int MaxPayloadExecutions = 32;

        /// <summary>一次施法内生成的攻击实例总数。</summary>
        public const int MaxAttackInstances = 64;

        private int payloadDepth;

        public int PayloadDepth => payloadDepth;
        public int PayloadExecutions { get; private set; }
        public int AttackInstances { get; private set; }

        /// <summary>第一次超限的原因；之后的拒绝不覆盖它，便于日志定位最早的瓶颈。</summary>
        public string Error { get; private set; } = string.Empty;

        public bool TryReserveAttack()
        {
            if (AttackInstances >= MaxAttackInstances) return Fail("attack_instance_budget_exhausted");
            AttackInstances++;
            return true;
        }

        /// <summary>进入一层触发器载荷。成功后必须与 <see cref="ExitPayload"/> 成对调用。</summary>
        public bool TryEnterPayload()
        {
            if (payloadDepth >= MaxPayloadDepth) return Fail("payload_depth_budget_exhausted");
            if (PayloadExecutions >= MaxPayloadExecutions) return Fail("payload_execution_budget_exhausted");
            payloadDepth++;
            PayloadExecutions++;
            return true;
        }

        public void ExitPayload()
        {
            payloadDepth = Math.Max(0, payloadDepth - 1);
        }

        /// <summary>
        /// 一次命中会同时触发多个触发器时，先检查整批是否放得下，避免只派生出前半批。
        /// 这里只检查不计数，实际执行仍逐项调用 <see cref="TryEnterPayload"/> 和 <see cref="TryReserveAttack"/>。
        /// </summary>
        public bool CanReservePayloadBatch(int payloadCount, int attackCount)
        {
            payloadCount = Math.Max(0, payloadCount);
            attackCount = Math.Max(0, attackCount);
            if (payloadDepth + 1 > MaxPayloadDepth) return Fail("payload_depth_budget_exhausted");
            if (PayloadExecutions + payloadCount > MaxPayloadExecutions) return Fail("payload_execution_budget_exhausted");
            if (AttackInstances + attackCount > MaxAttackInstances) return Fail("attack_instance_budget_exhausted");
            return true;
        }

        private bool Fail(string reason)
        {
            if (Error.Length == 0) Error = reason;
            return false;
        }
    }
}
