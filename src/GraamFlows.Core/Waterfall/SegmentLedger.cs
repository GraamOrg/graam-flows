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
        public double Stated, Balance, Scheduled, Unscheduled, Loss;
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
        return entry.Balance + (entry.Date == date ? entry.Scheduled + entry.Unscheduled + entry.Loss : 0);
    }

    /// <summary>What the segment was paid and written down on <paramref name="date" />; null when the group
    /// states no such segment.</summary>
    public (double Unscheduled, double Scheduled, double Loss)? PaidOn(string name, DateTime date)
    {
        if (!_segments.TryGetValue(name, out var entry))
            return null;
        return entry.Date == date ? (entry.Unscheduled, entry.Scheduled, entry.Loss) : (0, 0, 0);
    }

    public void PayScheduled(string name, DateTime date, double amount) => On(name, date, amount).Scheduled += amount;

    public void PayUnscheduled(string name, DateTime date, double amount) =>
        On(name, date, amount).Unscheduled += amount;

    public void WriteDown(string name, DateTime date, double amount) => On(name, date, amount).Loss += amount;

    private Entry On(string name, DateTime date, double amount)
    {
        var entry = _segments[name];
        if (entry.Date != date)
            (entry.Date, entry.Scheduled, entry.Unscheduled, entry.Loss) = (date, 0, 0, 0);
        entry.Balance -= amount;
        return entry;
    }
}
