using Lilith.Spells;
using NUnit.Framework;

public sealed class SpellExecutionBudgetTests
{
    [Test]
    public void NestedTriggers_StopAtMaxDepth()
    {
        SpellExecutionBudget budget = new();
        for (int i = 0; i < SpellExecutionBudget.MaxPayloadDepth; i++)
        {
            Assert.That(budget.TryEnterPayload(), Is.True);
        }

        Assert.That(budget.TryEnterPayload(), Is.False);
        Assert.That(budget.Error, Is.EqualTo("payload_depth_budget_exhausted"));

        // 退出一层后可以再进入同深度的兄弟分支。
        budget.ExitPayload();
        Assert.That(budget.TryEnterPayload(), Is.True);
    }

    [Test]
    public void SiblingTriggers_ShareOneExecutionBudget()
    {
        SpellExecutionBudget budget = new();
        for (int i = 0; i < SpellExecutionBudget.MaxPayloadExecutions; i++)
        {
            Assert.That(budget.TryEnterPayload(), Is.True);
            budget.ExitPayload();
        }

        Assert.That(budget.TryEnterPayload(), Is.False);
        Assert.That(budget.PayloadExecutions, Is.EqualTo(SpellExecutionBudget.MaxPayloadExecutions));
    }

    [Test]
    public void AttackInstances_StopAtLimit_AndKeepFirstError()
    {
        SpellExecutionBudget budget = new();
        for (int i = 0; i < SpellExecutionBudget.MaxAttackInstances; i++)
        {
            Assert.That(budget.TryReserveAttack(), Is.True);
        }

        Assert.That(budget.TryReserveAttack(), Is.False);
        Assert.That(budget.AttackInstances, Is.EqualTo(SpellExecutionBudget.MaxAttackInstances));
        Assert.That(budget.Error, Is.EqualTo("attack_instance_budget_exhausted"));
    }

    [Test]
    public void BatchCheck_RejectsWholeBatch_WithoutConsumingBudget()
    {
        SpellExecutionBudget budget = new();
        for (int i = 0; i < 60; i++) budget.TryReserveAttack();

        Assert.That(budget.CanReservePayloadBatch(payloadCount: 2, attackCount: 4), Is.True);
        Assert.That(budget.CanReservePayloadBatch(payloadCount: 2, attackCount: 5), Is.False);
        Assert.That(budget.AttackInstances, Is.EqualTo(60));
        Assert.That(budget.PayloadExecutions, Is.EqualTo(0));
    }
}
