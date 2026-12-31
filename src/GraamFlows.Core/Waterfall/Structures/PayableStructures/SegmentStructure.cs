using System.Xml.Linq;
using GraamFlows.Objects.DataObjects;
using GraamFlows.Waterfall.MarketTranche;

namespace GraamFlows.Waterfall.Structures.PayableStructures;

/// <summary>
///     Pays a Segment: a part of some classes' principal that the order pays by name, with a balance of its
///     own, and whose payments go on to those classes by an order of their own ("payments allocated to Segment
///     1, Segment 2 and Segment 3 will be aggregated and ... will be allocated in the following order of
///     priority: 1. Concurrently, to FG, GU and SG, pro rata, until retired 2. To GZ, until retired").
///     <para>
///         Segments whose payments are aggregated state the same order. Each payment is passed to it as it is
///         made: an order's steps take what they still have room for on the date, so the parts are allocated as
///         their sum is, as a date's scheduled and unscheduled principal are.
///     </para>
///     To the order above, a segment is a class: it has its own balance (<see cref="SegmentLedger" />), it is
///     paid pro rata by it, and a schedule over it and others counts it once.
/// </summary>
public class SegmentStructure : BasePayable
{
    private readonly SegmentLedger _ledger;

    public SegmentStructure(SegmentLedger ledger, string name, double balance, IPayable payable)
    {
        ledger.State(name, balance);
        _ledger = ledger;
        Name = name;
        Payable = payable;
    }

    public string Name { get; }

    /// <summary>The order the segment's payments are allocated by.</summary>
    public IPayable Payable { get; }

    public override bool IsLeaf => false;

    public override PrincipalReceipt PaySp(IPayable parent, DateTime cfDate, double prin, Action payRuleExec)
    {
        _ledger.PayScheduled(Name, cfDate, prin);
        return Payable.PaySp(this, cfDate, prin, payRuleExec);
    }

    public override PrincipalReceipt PayUsp(IPayable parent, DateTime cfDate, double prin, Action payRuleExec)
    {
        _ledger.PayUnscheduled(Name, cfDate, prin);
        return Payable.PayUsp(this, cfDate, prin, payRuleExec);
    }

    public override PrincipalReceipt PayRp(IPayable parent, DateTime cfDate, double prin, Action payRuleExec)
    {
        _ledger.PayUnscheduled(Name, cfDate, prin);
        return Payable.PayRp(this, cfDate, prin, payRuleExec);
    }

    public override void PayWritedown(IPayable parent, DateTime cfDate, double amount, Action payRuleExec)
    {
        _ledger.WriteDown(Name, cfDate, amount);
        Payable.PayWritedown(this, cfDate, amount, payRuleExec);
    }

    public override double PayInterest(IPayable caller, DateTime cfDate, double availableFunds,
        IRateProvider rateProvider, IEnumerable<DynamicTranche> allTranches)
    {
        return Payable.PayInterest(this, cfDate, availableFunds, rateProvider, allTranches);
    }

    public override double InterestDue(DateTime cfDate, IRateProvider rateProvider,
        IEnumerable<DynamicTranche> allTranches)
    {
        return Payable.InterestDue(cfDate, rateProvider, allTranches);
    }

    public override double BeginBalance(DateTime cfDate) => _ledger.BeginBalance(Name, cfDate);

    public override double CurrentBalance(DateTime cfDate) => Math.Max(_ledger.Balance(Name), 0);

    public override double WritedownCapacity(DateTime cfDate) =>
        Math.Min(CurrentBalance(cfDate), Payable.WritedownCapacity(cfDate));

    public override bool IsLockedOut(DateTime cfDate) => Payable.IsLockedOut(cfDate);

    public override double LockedOutBalance(DateTime cfDate) =>
        IsLockedOut(cfDate) ? CurrentBalance(cfDate) : 0;

    /// <summary>Itself: what is above it counts the segment's balance, never the classes' (they may be paid
    /// through another segment, or by an accrual class's accretion).</summary>
    public override HashSet<IPayable> Leafs() => new() { this };

    public override List<IPayable> GetChildren() => new() { Payable };

    /// <summary>One segment named in two steps of an order is one balance.</summary>
    public override bool Equals(object? obj) =>
        obj is SegmentStructure other && ReferenceEquals(_ledger, other._ledger) && Name == other.Name;

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Name);

    public override string Describe(int level)
    {
        var tabs = string.Concat(Enumerable.Repeat("\t", level));
        return $"{tabs}SEGMENT('{Name}',\n{Payable.Describe(level + 1)})";
    }

    public override XElement DescribeXml()
    {
        var element = new XElement("SEGMENT", new XAttribute("Name", Name));
        element.Add(Payable.DescribeXml());
        return element;
    }
}
