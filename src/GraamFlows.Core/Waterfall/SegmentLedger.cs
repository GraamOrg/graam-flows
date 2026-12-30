namespace GraamFlows.Waterfall;

/// <summary>
///     What is left of each Segment of a group: part of some classes' principal that the group's
///     order pays by name ("For purposes of calculating distributions of principal, certain Classes will be
///     apportioned as Segments"). Each principal source's step builds structures of its own, and an order pays
///     a Segment in more than one step, so its balance is kept here, once per group.
/// </summary>
public class SegmentLedger
{
    private readonly Dictionary<string, Entry> _segments = new(StringComparer.Ordinal);

    private sealed class Entry
    {
        public double Stated, Balance, PaidOnDate;
        public DateTime Date;
    }

    /// <summary>States a segment's balance the first time it is named; the same balance every other time.</summary>
    public void State(string name, double balance)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("A SEGMENT names the segment it pays.");
        if (!double.IsFinite(balance) || balance <= 0)
            throw new ArgumentException($"Segment {name} states a balance of {balance}; state one over 0.");
        if (!_segments.TryGetValue(name, out var entry))
            _segments[name] = new Entry { Stated = balance, Balance = balance };
        else if (Math.Abs(entry.Stated - balance) > 0.005)
            throw new ArgumentException(
                $"Segment {name} is stated at {entry.Stated:N2} and at {balance:N2}; state one balance.");
    }

    public double Balance(string name) => _segments[name].Balance;

    /// <summary>The balance <paramref name="date" /> opened with.</summary>
    public double BeginBalance(string name, DateTime date)
    {
        var entry = _segments[name];
        return entry.Balance + (entry.Date == date ? entry.PaidOnDate : 0);
    }

    public void Pay(string name, DateTime date, double amount)
    {
        var entry = _segments[name];
        if (entry.Date != date)
            (entry.Date, entry.PaidOnDate) = (date, 0);
        entry.PaidOnDate += amount;
        entry.Balance -= amount;
    }
}
