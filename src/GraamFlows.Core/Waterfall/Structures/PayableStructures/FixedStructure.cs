using System.Globalization;
using System.Xml.Linq;
using GraamFlows.Objects.DataObjects;
using GraamFlows.Waterfall.MarketTranche;

namespace GraamFlows.Waterfall.Structures.PayableStructures;

/// <summary>
///     Pays the fixed leg up to a stated dollar amount each payment date, and everything past it to
///     the support leg; once the support is retired the rest returns to the fixed leg ("1. Up to
///     $1,005,000 in each month to BC until retired. 2. To BE until retired. 3. To BC until
///     retired."). An amount not paid on a date is not made up on a later one.
///
///     The amount is one amount per payment date, whatever the principal it is paid from: what the
///     scheduled principal paid the fixed leg leaves that much less for the prepaid and the
///     recovered (graam-flows#246). Each source's step builds a structure of its own, so what a date
///     has paid is kept outside this one, in the group's <see cref="FixedAmountLedger" />.
/// </summary>
public class FixedStructure : BasePayable
{
    private readonly FixedAmountLedger _ledger;
    private string? _ledgerKey;

    public FixedStructure(IDealVariableProvider dealVars, string fixedVar, IPayable @fixed, IPayable support,
        FixedAmountLedger? ledger = null)
    {
        _ledger = ledger ?? new FixedAmountLedger();
        FixedAmtVar = fixedVar;
        Fixed = @fixed;
        Support = support;
        DealVars = dealVars;
    }

    public FixedStructure(double fixedAmt, IPayable @fixed, IPayable support, FixedAmountLedger? ledger = null)
    {
        _ledger = ledger ?? new FixedAmountLedger();
        FixedAmtConst = fixedAmt;
        Fixed = @fixed;
        Support = support;
        FixedAmtVar = null;
        DealVars = null;
    }

    public IPayable Fixed { get; }
    public IPayable Support { get; }
    public string FixedAmtVar { get; }
    public double FixedAmtConst { get; }
    public IDealVariableProvider DealVars { get; }

    public override bool IsLeaf => false;

    public override PrincipalReceipt PaySp(IPayable parent, DateTime cfDate, double prin, Action payRuleExec)
    {
        return PayPrincipal(cfDate, prin, (payable, amt) => payable.PaySp(this, cfDate, amt, payRuleExec), payRuleExec);
    }

    public override PrincipalReceipt PayUsp(IPayable parent, DateTime cfDate, double prin, Action payRuleExec)
    {
        return PayPrincipal(cfDate, prin, (payable, amt) => payable.PayUsp(this, cfDate, amt, payRuleExec), payRuleExec);
    }

    public override PrincipalReceipt PayRp(IPayable parent, DateTime cfDate, double prin, Action payRuleExec)
    {
        return PayPrincipal(cfDate, prin, (payable, amt) => payable.PayRp(this, cfDate, amt, payRuleExec), payRuleExec);
    }

    public override void PayWritedown(IPayable parent, DateTime cfDate, double amount, Action payRuleExec)
    {
        AllocateWritedown(cfDate, amount, (payable, amt) => payable.PayWritedown(this, cfDate, amt, payRuleExec), payRuleExec);
    }

    public override double PayInterest(IPayable caller, DateTime cfDate, double availableFunds,
        IRateProvider rateProvider, IEnumerable<DynamicTranche> allTranches)
    {
        // For FIXED structure, pay fixed first, then support
        var paid = Fixed.PayInterest(this, cfDate, availableFunds, rateProvider, allTranches);
        paid += Support.PayInterest(this, cfDate, availableFunds - paid, rateProvider, allTranches);
        return paid;
    }

    public override double InterestDue(DateTime cfDate, IRateProvider rateProvider,
        IEnumerable<DynamicTranche> allTranches)
    {
        return Fixed.InterestDue(cfDate, rateProvider, allTranches) +
               Support.InterestDue(cfDate, rateProvider, allTranches);
    }

    public override string Describe(int level)
    {
        var tabs = string.Concat(Enumerable.Repeat("\t", level));
        if (FixedAmtVar != null)
            return $"{tabs}FIXED('{FixedAmtVar}', \n{Fixed.Describe(level + 1)}, \n{Support.Describe(level + 1)})\n";

        return $"{tabs}FIXED({FixedAmtConst},\n{Fixed.Describe(level + 1)}, \n{Support.Describe(level + 1)})\n";
    }

    public override XElement DescribeXml()
    {
        var element = new XElement("FIXED");
        if (FixedAmtVar != null)
            element.Add(new XAttribute("FixedAmtVar", FixedAmtVar));
        else
            element.Add(new XAttribute("FixedAmtConst", FixedAmtConst));

        var seniors = new XElement("Fixed");
        seniors.Add(Fixed.DescribeXml());

        var subs = new XElement("Subs");
        subs.Add(Support.DescribeXml());
        element.Add(seniors);
        element.Add(subs);
        return element;
    }

    public override HashSet<IPayable> Leafs()
    {
        var set = new HashSet<IPayable>();
        set.UnionWith(Fixed.Leafs());
        set.UnionWith(Support.Leafs());
        return set;
    }

    public override List<IPayable> GetChildren()
    {
        return new List<IPayable> { Fixed, Support };
    }

    private double GetFixedAmt(DateTime asOfDate)
    {
        return DealVars?.GetVariable(FixedAmtVar, asOfDate) ?? FixedAmtConst;
    }

    /// <summary>What names this amount in the group's ledger: the amount and the classes it is paid to.</summary>
    private string LedgerKey => _ledgerKey ??=
        $"{FixedAmtVar ?? FixedAmtConst.ToString("R", CultureInfo.InvariantCulture)}|{Fixed.Describe(0)}";

    private PrincipalReceipt PayPrincipal(DateTime cfDate, double prin, Func<IPayable, double, PrincipalReceipt> pay,
        Action payRuleExec)
    {
        var receipt = PrincipalReceipt.None;
        if (Math.Abs(prin) < .01)
            return receipt;
        payRuleExec.Invoke();
        // What this date's other principal has already paid the fixed leg comes off its amount.
        var amountLeft = Math.Max(GetFixedAmt(cfDate) - _ledger.PaidOn(LedgerKey, cfDate), 0);
        var toFixed = Math.Min(Math.Min(Fixed.CurrentBalance(cfDate), amountLeft), prin);
        var fixedReceipt = pay.Invoke(Fixed, toFixed);
        _ledger.Add(LedgerKey, cfDate, fixedReceipt.Paid);
        receipt += fixedReceipt;
        var remaining = prin - toFixed;
        var toSupport = Math.Min(remaining, Support.CurrentBalance(cfDate));
        receipt += pay.Invoke(Support, toSupport);
        // The support is retired: the rest is the fixed leg's, whatever its amount.
        receipt += pay.Invoke(Fixed, remaining - toSupport);
        return receipt;
    }

    /// <summary>A loss is not a payment of the amount: it neither uses the date's amount nor is reduced by it.</summary>
    private void AllocateWritedown(DateTime cfDate, double amount, Action<IPayable, double> writeDown, Action payRuleExec)
    {
        if (Math.Abs(amount) < .01)
            return;
        payRuleExec.Invoke();
        var toFixed = Math.Min(Math.Min(Fixed.CurrentBalance(cfDate), GetFixedAmt(cfDate)), amount);
        writeDown.Invoke(Fixed, toFixed);
        var remaining = amount - toFixed;
        var toSupport = Math.Min(remaining, Support.CurrentBalance(cfDate));
        writeDown.Invoke(Support, toSupport);
        writeDown.Invoke(Fixed, remaining - toSupport);
    }
}
