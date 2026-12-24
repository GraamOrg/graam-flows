using GraamFlows.Api.Models;
using GraamFlows.Domain;
using GraamFlows.Waterfall;
using ExpenseTranche = GraamFlows.Waterfall.Tranche;
using NoteTranche = GraamFlows.Domain.Tranche;

namespace GraamFlows.Api.Transformers;

/// <summary>
///     Maps <see cref="DealDto.GroupFirstPayDates" /> onto the deal, once its classes, structures and
///     expenses are built. Shared by the API controller and the CLI runner so the two stay in sync.
///     The engine checks the statement against the deal and its collateral (<see cref="GroupStarts" />).
/// </summary>
public static class GroupFirstPayDatesMapper
{
    public static void Apply(DealDto dto, Deal deal)
    {
        if (dto.GroupFirstPayDates is not { Count: > 0 } stated)
            return;
        foreach (var (group, date) in stated)
            if (date == default)
                throw new InvalidOperationException(
                    $"Deal {dto.DealName}: groupFirstPayDates states no date for group {group}.");
        deal.GroupFirstPayDates = stated.ToDictionary(kv => kv.Key, kv => kv.Value.Date, StringComparer.Ordinal);

        var starts = GroupStarts.For(deal)!;
        var byName = dto.Tranches.GroupBy(t => t.TrancheName, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var structure in deal.DealStructures)
        {
            var start = starts.Of(structure);
            foreach (var tranche in starts.TranchesOf(structure))
                switch (tranche)
                {
                    // A class with no dates of its own takes its group's, where it took the projection date.
                    case NoteTranche note when byName.TryGetValue(note.TrancheName, out var t) && t.FirstPayDate == null:
                        note.FirstPayDate = start;
                        if (t.FirstSettleDate == null && dto.ClosingDate == null)
                            note.FirstSettleDate = start.AddMonths(-1);
                        break;
                    // An expense row was dated on the deal's first note's calendar (ExpenseCalendar).
                    case ExpenseTranche expense:
                        expense.FirstPayDate = start;
                        break;
                }
        }
    }
}
