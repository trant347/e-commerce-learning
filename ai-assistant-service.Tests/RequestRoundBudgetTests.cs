using ai_assistant_service.Services;
using Xunit;

namespace ai_assistant_service.Tests;

public class RequestRoundBudgetTests
{
    [Fact]
    public void ExhaustedWorkingRounds_DoNotConsumeReservedAnswer()
    {
        var budget = new RequestRoundBudget(5);
        for (var round = 0; round < 4; round++)
            budget.Spend();

        Assert.False(budget.TrySpend());
        Assert.Throws<RoundBudgetExceededException>(() => budget.Spend());
        Assert.True(budget.TrySpendFinalAnswer());
        Assert.False(budget.TrySpendFinalAnswer());
        Assert.False(budget.TrySpend());
    }

    [Fact]
    public void FinalAnswer_ClosesUnusedWorkingRounds()
    {
        var budget = new RequestRoundBudget(5);
        budget.Spend();

        Assert.True(budget.TrySpendFinalAnswer());
        Assert.False(budget.TrySpend());
        Assert.Throws<RoundBudgetExceededException>(() => budget.Spend());
    }

    [Fact]
    public void ConcurrentClaims_StayWithinWorkingAndFinalLimits()
    {
        var budget = new RequestRoundBudget(5);
        var workingRounds = 0;
        var finalRounds = 0;
        Parallel.For(0, 32, _ =>
        {
            if (budget.TrySpend())
                Interlocked.Increment(ref workingRounds);
        });
        Parallel.For(0, 32, _ =>
        {
            if (budget.TrySpendFinalAnswer())
                Interlocked.Increment(ref finalRounds);
        });

        Assert.Equal(4, workingRounds);
        Assert.Equal(1, finalRounds);
    }
}
