using System.Xml.Linq;
using GraamFlows.Objects.DataObjects;
using GraamFlows.Waterfall.MarketTranche;

namespace GraamFlows.Waterfall.Structures.PayableStructures;

public abstract class BasePayable : IPayable
{
    public abstract PrincipalReceipt PaySp(IPayable caller, DateTime cfDate, double prin, Action payRuleExec);
    public abstract PrincipalReceipt PayUsp(IPayable caller, DateTime cfDate, double prin, Action payRuleExec);
    public abstract PrincipalReceipt PayRp(IPayable caller, DateTime cfDate, double prin, Action payRuleExec);
    public abstract void PayWritedown(IPayable caller, DateTime cfDate, double amount, Action payRuleExec);

    public abstract double PayInterest(IPayable caller, DateTime cfDate, double availableFunds,
        IRateProvider rateProvider, IEnumerable<DynamicTranche> allTranches);

    public abstract double InterestDue(DateTime cfDate, IRateProvider rateProvider,
        IEnumerable<DynamicTranche> allTranches);

    /// <summary>
    /// Default implementation: delegate sequentially to child payables.
    /// Overridden by SequentialStructure and DynamicClass for proper behavior.
    /// </summary>
    public virtual double PayInterestShortfall(DateTime cfDate, double availableFunds)
    {
        var totalPaid = 0.0;
        var remaining = availableFunds;
        foreach (var child in GetChildren())
        {
            if (remaining < 0.01) break;
            var paid = child.PayInterestShortfall(cfDate, remaining);
            totalPaid += paid;
            remaining -= paid;
        }
        return totalPaid;
    }

    public abstract string Describe(int level);
    public abstract XElement DescribeXml();
    public abstract HashSet<IPayable> Leafs();
    public abstract bool IsLeaf { get; }
    public abstract List<IPayable> GetChildren();

    public virtual double BeginBalance(DateTime cfDate)
    {
        return Leafs().Sum(leaf => leaf.BeginBalance(cfDate));
    }

    /// <summary>
    ///     What the payable can still be paid: its classes' balances. A composite holding a leg at a fixed
    ///     balance below it (<see cref="SinglePlannedAmortizationClass" />: "to C, until the Class Principal
    ///     Balance of C is reduced to $4,500,000") takes its room from its children instead, each net of
    ///     its hold, so a parent offering it principal never offers the held part (graam-harmony#6682).
    ///     Summing the leaves counted the held balance as room: a SEQ whose last step is held took more
    ///     than it could pay and sent the excess past its SPLIT's other leg.
    /// </summary>
    public virtual double CurrentBalance(DateTime cfDate)
    {
        return HoldsALeg
            ? GetChildren().Sum(child => child.CurrentBalance(cfDate))
            : Leafs().Sum(leaf => leaf.CurrentBalance(cfDate));
    }

    private bool? _holdsALeg;

    /// <summary>Whether a leg held at a fixed balance (SPAC) is among this composite's descendants.</summary>
    internal bool HoldsALeg => _holdsALeg ??= !IsLeaf && GetChildren().Any(child =>
        child is SinglePlannedAmortizationClass || child is BasePayable { HoldsALeg: true });

    public virtual double WritedownCapacity(DateTime cfDate)
    {
        return Leafs().Sum(leaf => leaf.WritedownCapacity(cfDate));
    }

    public virtual bool IsLockedOut(DateTime cfDate)
    {
        return Leafs().All(leaf => leaf.IsLockedOut(cfDate));
    }

    public virtual double LockedOutBalance(DateTime cfDate)
    {
        return Leafs().Sum(leaf => leaf.LockedOutBalance(cfDate));
    }
}