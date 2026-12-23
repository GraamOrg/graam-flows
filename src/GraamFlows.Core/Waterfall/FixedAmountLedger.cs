namespace GraamFlows.Waterfall;

/// <summary>
///     What each FIXED amount of a group has paid on the payment date being run. The date's scheduled,
///     prepaid and recovered principal are paid by separate steps, each through a structure of its own,
///     so an amount stated once per date ("up to $1,005,000 in each month to BC") is shared through here
///     (graam-flows#246).
///
///     Only the latest date is held: an amount starts again on the next date, and what a date did not
///     pay is not carried to it.
/// </summary>
public class FixedAmountLedger
{
    private readonly Dictionary<string, (DateTime Date, double Paid)> _paid = new(StringComparer.Ordinal);

    public double PaidOn(string key, DateTime date) =>
        _paid.TryGetValue(key, out var entry) && entry.Date == date ? entry.Paid : 0;

    public void Add(string key, DateTime date, double paid) => _paid[key] = (date, PaidOn(key, date) + paid);
}
