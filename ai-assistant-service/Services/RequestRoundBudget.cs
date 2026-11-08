namespace ai_assistant_service.Services;

/// <summary>One shared decision/model limit, with one round reserved for the final answer.</summary>
public sealed class RequestRoundBudget(int maximumRounds)
{
    private readonly int _workingRoundLimit = maximumRounds >= 1
        ? maximumRounds - 1
        : throw new ArgumentOutOfRangeException(nameof(maximumRounds));
    private int _spent;
    private int _repairClaimed;
    private bool _finalAnswerSpent;
    private readonly object _lock = new();

    public bool TrySpend()
    {
        lock (_lock)
        {
            if (_finalAnswerSpent || _spent >= _workingRoundLimit)
                return false;
            _spent++;
            return true;
        }
    }

    public bool TryClaimRepair() =>
        Interlocked.CompareExchange(ref _repairClaimed, 1, 0) == 0;

    public void Spend()
    {
        if (!TrySpend())
            throw new RoundBudgetExceededException();
    }

    public bool TrySpendFinalAnswer()
    {
        lock (_lock)
        {
            if (_finalAnswerSpent)
                return false;
            _finalAnswerSpent = true;
            return true;
        }
    }

    public bool MaxCallReached()
    {
        lock (_lock)
            return _finalAnswerSpent || _spent >= _workingRoundLimit;
    }
}

/// <summary>Signals that another decision or model call cannot fit within the request budget.</summary>
public sealed class RoundBudgetExceededException()
    : Exception("The request-wide decision and model round budget was exhausted.");
