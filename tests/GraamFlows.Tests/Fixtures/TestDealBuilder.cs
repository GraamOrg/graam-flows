using GraamFlows.Assumptions;
using GraamFlows.Domain;
using GraamFlows.Factories;
using GraamFlows.Objects.DataObjects;
using GraamFlows.Objects.TypeEnum;
using GraamFlows.Objects.Util;
using GraamFlows.RulesEngine;
using GraamFlows.Tests.Helpers;
using GraamFlows.Waterfall.MarketTranche;

namespace GraamFlows.Tests.Fixtures;

/// <summary>
/// Fluent builder for constructing minimal Deal objects for unit testing
/// the ComposableStructure waterfall engine.
/// </summary>
public class TestDealBuilder
{
    private readonly Deal _deal;
    private readonly DateTime _projectionDate;
    private readonly DateTime _firstPayDate;
    private readonly List<(string Name, double Balance, double Coupon, int SubOrder)> _tranches = new();
    private readonly List<(string Name, string Formula, string Group)> _payRuleFormulas = new();
    private List<string>? _executionOrder;
    private string _interestTreatment = "Collateral";
    private double _balanceAtIssuance;
    private WaterfallOrderEnum _waterfallOrder = WaterfallOrderEnum.Standard;
    private OcTargetConfig? _ocTargetConfig;
    private ReinvestmentConfig? _reinvestmentConfig;
    private List<CoverageLevelConfig>? _coverageCascade;
    private IncentiveFeeConfig? _incentiveFee;
    private IReadOnlyList<string>? _expensesAfterInterest;
    private IReadOnlyList<string>? _expensesFromPrincipal;
    private bool _writeNotesDownToPool;
    private WritedownSize _writedownSize = WritedownSize.PeriodLoss;
    private bool _writesUp;
    private bool _excessTurboToPool;
    private PrincipalAfterNotesConfig? _principalAfterNotes;
    private IReadOnlyList<DeferrableNoteConfig>? _deferrableNotes;
    private IReadOnlyList<string>? _interestFromPrincipal;
    private InterestDiversionConfig? _interestDiversion;

    public TestDealBuilder(
        string dealName = TestConstants.DefaultDealName,
        DateTime? projectionDate = null)
    {
        _projectionDate = projectionDate ?? TestConstants.DefaultProjectionDate;
        _firstPayDate = _projectionDate.AddMonths(1);
        _deal = new Deal(dealName, _projectionDate);
        _deal.CashflowEngine = "ComposableStructure";
        _deal.WaterfallType = "ComposableStructure";
    }

    private string? _firstPeriodCollateralPolicy;
    private DateTime? _collateralAccrualStartDate;
    private DateTime? _firstSettleDate;

    /// <summary>
    ///     Override the tranches' FirstSettleDate, which otherwise sits exactly one month
    ///     before the first pay date. That default is why no fixture could express a deal
    ///     whose first Payment Date is MONTHS after closing — routine in CLOs, which skip a
    ///     quarter for the ramp — and the API maps FirstSettleDate from the deal's
    ///     ClosingDate, so a real deal reaches the engine with exactly that shape (#4848).
    /// </summary>
    public TestDealBuilder WithFirstSettleDate(DateTime settleDate)
    {
        _firstSettleDate = settleDate;
        return this;
    }

    public TestDealBuilder WithInterestTreatment(string treatment)
    {
        _interestTreatment = treatment;
        return this;
    }

    /// <summary>
    ///     Pay frequency for every tranche added SO FAR (12 monthly, 4 quarterly, 2
    ///     semi-annual), with the matching first pay date. Quarterly matters here: the
    ///     re-timing is monthly-only, so a non-monthly deal is precisely the case where the
    ///     default policy has to fold rather than discard.
    /// </summary>
    public TestDealBuilder WithPayFrequency(int payFrequency, DateTime? firstPayDate = null)
    {
        if (_deal.Tranches.Count == 0)
            throw new InvalidOperationException(
                "WithPayFrequency applies to the tranches added so far — call it AFTER "
                + "WithTranche, or it silently does nothing and the test measures a monthly "
                + "deal while claiming to measure a quarterly one.");

        foreach (var t in _deal.Tranches.OfType<Tranche>())
        {
            t.PayFrequency = payFrequency;
            if (firstPayDate.HasValue)
                t.FirstPayDate = firstPayDate.Value;
        }

        return this;
    }

    /// <summary>
    ///     Payment delay, in days, for every tranche added SO FAR (each is added with none): the
    ///     accrual period ends that many days before the Payment Date.
    /// </summary>
    public TestDealBuilder WithPayDelay(int days)
    {
        if (_deal.Tranches.Count == 0)
            throw new InvalidOperationException(
                "WithPayDelay applies to the tranches added so far — call it AFTER WithTranche.");

        foreach (var t in _deal.Tranches.OfType<Tranche>())
            t.PayDelay = days;
        return this;
    }

    /// <summary>
    ///     Day count for every tranche added SO FAR (each is added at "30/360", Bond Basis).
    /// </summary>
    public TestDealBuilder WithDayCount(string dayCount)
    {
        if (_deal.Tranches.Count == 0)
            throw new InvalidOperationException(
                "WithDayCount applies to the tranches added so far — call it AFTER WithTranche.");

        foreach (var t in _deal.Tranches.OfType<Tranche>())
            t.DayCount = dayCount;
        return this;
    }

    /// <summary>
    /// Set the first-period collateral policy and, optionally, an explicit accrual-start
    /// boundary. Leaving both unset is the default the engine has always had.
    /// </summary>
    public TestDealBuilder WithFirstPeriodCollateral(string? policy, DateTime? accrualStart = null)
    {
        _firstPeriodCollateralPolicy = policy;
        _collateralAccrualStartDate = accrualStart;
        return this;
    }

    public TestDealBuilder WithWaterfallOrder(WaterfallOrderEnum order)
    {
        _waterfallOrder = order;
        return this;
    }

    public TestDealBuilder WithExecutionOrder(params string[] steps)
    {
        _executionOrder = steps.ToList();
        return this;
    }

    public TestDealBuilder WithTranche(string name, double balance, double couponPct,
        int subOrder = 0, string cashflowType = "PI", string trancheType = "Offered",
        string couponType = "Fixed", string groupNum = "1", string? couponFormula = null)
    {
        _tranches.Add((name, balance, couponPct, subOrder));
        _balanceAtIssuance += balance;

        _deal.Tranches.Add(new Tranche
        {
            TrancheName = name,
            DealName = _deal.DealName,
            OriginalBalance = balance,
            Factor = 1.0,
            CouponType = couponFormula != null ? "Formula" : couponType,
            CouponFormula = couponFormula,
            FixedCoupon = couponPct,
            TrancheType = trancheType,
            CashflowType = cashflowType,
            ClassReference = name,
            FirstPayDate = _firstPayDate,
            FirstSettleDate = _firstSettleDate ?? _firstPayDate.AddMonths(-1),
            LegalMaturityDate = _firstPayDate.AddYears(10),
            StatedMaturityDate = _firstPayDate.AddYears(8),
            PayFrequency = 12,
            PayDelay = 0,
            PayDay = _firstPayDate.Day,
            DayCount = "30/360",
            BusinessDayConvention = "Following",
            HolidayCalendar = "Settlement",
            Deal = _deal
        });

        _deal.DealStructures.Add(new DealStructure
        {
            DealName = _deal.DealName,
            ClassGroupName = name,
            SubordinationOrder = subOrder,
            PayFrom = "Sequential",
            GroupNum = groupNum
        });

        return this;
    }

    /// <summary>
    ///     Adds an excess-servicing IO strip (Class A-IO-S) — a notional IO
    ///     Reference tranche whose DealStructure pays from ExcessServicing, so
    ///     ComposableStructure pays it from the period servicing fee.
    /// </summary>
    public TestDealBuilder WithExcessServicingStrip(string name, double notional, int subOrder = 100)
    {
        _deal.Tranches.Add(new Tranche
        {
            TrancheName = name,
            DealName = _deal.DealName,
            OriginalBalance = notional,
            Factor = 1.0,
            CouponType = "None",
            FixedCoupon = 0,
            TrancheType = "Reference",
            CashflowType = "IO",
            ClassReference = name,
            FirstPayDate = _firstPayDate,
            FirstSettleDate = _firstSettleDate ?? _firstPayDate.AddMonths(-1),
            LegalMaturityDate = _firstPayDate.AddYears(10),
            StatedMaturityDate = _firstPayDate.AddYears(8),
            PayFrequency = 12,
            PayDelay = 0,
            PayDay = _firstPayDate.Day,
            DayCount = "30/360",
            BusinessDayConvention = "Following",
            HolidayCalendar = "Settlement",
            Deal = _deal
        });

        _deal.DealStructures.Add(new DealStructure
        {
            DealName = _deal.DealName,
            ClassGroupName = name,
            SubordinationOrder = subOrder,
            PayFrom = "ExcessServicing",
            GroupNum = "1"
        });

        return this;
    }

    /// <summary>
    ///     Adds an extra tranche into an EXISTING class (shared ClassReference)
    ///     without a new DealStructure — producing a multi-tranche (combined /
    ///     exchangeable) class, so a single recipient resolves to >1
    ///     DynamicTranche. Used to exercise the EXCESS_RELEASE split.
    /// </summary>
    public TestDealBuilder WithTrancheInClass(string className, string trancheName,
        double balance, double couponPct, string cashflowType = "PI",
        string couponType = "Fixed", string trancheType = "Offered")
    {
        _balanceAtIssuance += balance;

        _deal.Tranches.Add(new Tranche
        {
            TrancheName = trancheName,
            DealName = _deal.DealName,
            OriginalBalance = balance,
            Factor = 1.0,
            CouponType = couponType,
            FixedCoupon = couponPct,
            TrancheType = trancheType,
            CashflowType = cashflowType,
            ClassReference = className,
            FirstPayDate = _firstPayDate,
            FirstSettleDate = _firstSettleDate ?? _firstPayDate.AddMonths(-1),
            LegalMaturityDate = _firstPayDate.AddYears(10),
            StatedMaturityDate = _firstPayDate.AddYears(8),
            PayFrequency = 12,
            PayDelay = 0,
            PayDay = _firstPayDate.Day,
            DayCount = "30/360",
            BusinessDayConvention = "Following",
            HolidayCalendar = "Settlement",
            Deal = _deal
        });

        return this;
    }

    /// <summary>
    ///     Adds an exchangeable (MACR / combined / recombinable) class: a notional
    ///     Exchanged tranche whose cashflow is the proportional sum of its component
    ///     tranches' cashflows — principal AND interest — wired via a
    ///     PayFrom=Exchange DealStructure + ExchShares (share = full component
    ///     balance, i.e. a 100% combination). The component tranches must already be
    ///     added. Exchanged classes are excluded from the cash-consuming DealClasses,
    ///     so the class mirrors — never double-counts — the primaries.
    /// </summary>
    /// <summary>
    ///     An exchange class whose components are named with explicit QUANTITIES — a constant
    ///     fraction of each component tranche's original face, as an exchange proportion is
    ///     defined. Anything short of 100% is a recombination drawn from part of a component.
    /// </summary>
    /// <summary>
    ///     An interest-only tranche whose notional tracks another bond and which SHARES that
    ///     bond's class (`ClassReference`) — the shape a MACR strip has, and the reason an
    ///     exchange component must resolve to a tranche rather than to its containing class.
    /// </summary>
    public TestDealBuilder WithNotionalIoTranche(string name, string tracks, double couponPct)
    {
        var parent = _deal.Tranches.First(t => t.TrancheName == tracks);
        _deal.Tranches.Add(new Tranche
        {
            TrancheName = name,
            DealName = _deal.DealName,
            OriginalBalance = parent.OriginalBalance,
            Factor = 1.0,
            CouponType = "Fixed",
            FixedCoupon = couponPct,
            TrancheType = "Exchanged",
            CashflowType = "IO",
            ClassReference = tracks,
            FirstPayDate = _firstPayDate,
            FirstSettleDate = _firstSettleDate ?? _firstPayDate.AddMonths(-1),
            LegalMaturityDate = _firstPayDate.AddYears(10),
            StatedMaturityDate = _firstPayDate.AddYears(8),
            PayFrequency = 12,
            PayDelay = 0,
            PayDay = _firstPayDate.Day,
            DayCount = "30/360",
            BusinessDayConvention = "Following",
            HolidayCalendar = "Settlement",
            Deal = _deal
        });

        // A real strip declares the bond it is cut from, the way a MACR strip does.
        _deal.DealStructures.Add(new DealStructure
        {
            DealName = _deal.DealName,
            ClassGroupName = name,
            SubordinationOrder = 90,
            PayFrom = "Exchange",
            ExchangableTranche = tracks,
            GroupNum = "1"
        });
        _deal.ExchShares.Add(new ExchShare
        {
            DealName = _deal.DealName,
            ClassGroupName = name,
            TrancheName = tracks,
            Quantity = parent.OriginalBalance
        });

        return this;
    }

    public TestDealBuilder WithExchangeClassOfQuantities(string name, int subOrder,
        params (string Tranche, double Quantity)[] components)
    {
        WithExchangeClass(name, subOrder, wellFormed: true,
            components.Select(c => c.Tranche).ToArray());

        // replace the 100% shares the base overload wrote
        foreach (var stale in _deal.ExchShares
                     .Where(es => es.ClassGroupName == name).ToList())
            _deal.ExchShares.Remove(stale);

        foreach (var c in components)
            _deal.ExchShares.Add(new ExchShare
            {
                DealName = _deal.DealName,
                ClassGroupName = name,
                TrancheName = c.Tranche,
                Quantity = c.Quantity
            });

        return this;
    }

    private double _forwardExchangeBalance = 100_000_000;

    public TestDealBuilder WithExchangeClass(string name, int subOrder,
        params string[] componentTranches)
        => WithExchangeClass(name, subOrder, wellFormed: true, componentTranches);

    /// <summary>
    ///     An exchangeable class that states its OWN fixed coupon, rather than deriving one from
    ///     the deal (`eff_wac`). That distinction is load-bearing: a stated coupon means the class
    ///     has independent economics and must accrue from it, where a derived one means the class
    ///     is a view of its components and must mirror them (#4572).
    /// </summary>
    public TestDealBuilder WithExchangeClassStatingCoupon(string name, int subOrder, double couponPct,
        params string[] componentTranches)
    {
        WithExchangeClass(name, subOrder, wellFormed: true, componentTranches);
        var t = (Tranche)_deal.Tranches.First(x => x.TrancheName == name);
        t.CouponType = "Fixed";
        t.CouponFormula = null;
        t.FixedCoupon = couponPct;
        return this;
    }

    /// <summary>
    ///     Overload allowing a deliberately malformed Exchanged class for negative
    ///     tests: <paramref name="wellFormed" /> = false omits the ExchangableTranche
    ///     reference (and ExchShares), reproducing a class typed Exchanged with no
    ///     component notes (e.g. a mis-extracted plain debt note).
    /// </summary>
    public TestDealBuilder WithExchangeClass(string name, int subOrder, bool wellFormed,
        params string[] componentTranches)
    {
        // Tolerate a FORWARD reference. An exchange of an exchange has to be declarable before
        // the thing it depends on, or a test cannot put the engine in dependency-violating
        // order — which is the only way to prove the settlement sort does anything (#73).
        var componentBalances = componentTranches
            .Select(c => _deal.Tranches.FirstOrDefault(t => t.TrancheName == c)?.OriginalBalance ?? 0.0)
            .ToList();

        _deal.Tranches.Add(new Tranche
        {
            TrancheName = name,
            DealName = _deal.DealName,
            OriginalBalance = componentBalances.Sum() > 0
                ? componentBalances.Sum()
                : _forwardExchangeBalance,
            Factor = 1.0,
            CouponType = "Formula",
            CouponFormula = "eff_wac",
            TrancheType = "Exchanged",
            CashflowType = "PI",
            ClassReference = name,
            FirstPayDate = _firstPayDate,
            FirstSettleDate = _firstSettleDate ?? _firstPayDate.AddMonths(-1),
            LegalMaturityDate = _firstPayDate.AddYears(10),
            StatedMaturityDate = _firstPayDate.AddYears(8),
            PayFrequency = 12,
            PayDelay = 0,
            PayDay = _firstPayDate.Day,
            DayCount = "30/360",
            BusinessDayConvention = "Following",
            HolidayCalendar = "Settlement",
            Deal = _deal
        });

        _deal.DealStructures.Add(new DealStructure
        {
            DealName = _deal.DealName,
            ClassGroupName = name,
            SubordinationOrder = subOrder,
            PayFrom = "Exchange",
            ExchangableTranche = wellFormed ? string.Join(",", componentTranches) : null,
            GroupNum = "1"
        });

        if (wellFormed)
            for (var i = 0; i < componentTranches.Length; i++)
                _deal.ExchShares.Add(new ExchShare
                {
                    DealName = _deal.DealName,
                    ClassGroupName = name,
                    TrancheName = componentTranches[i],
                    Quantity = componentBalances[i]
                });

        return this;
    }

    /// <summary>A class's guaranteed maturity (a Guaranteed Maturity Class's GMC Mandatory Redemption).</summary>
    public TestDealBuilder WithGuaranteedMaturity(string name, DateTime date)
    {
        ((Tranche)_deal.Tranches.First(t => t.TrancheName == name)).GuaranteedMaturityDate = date;
        return this;
    }

    /// <summary>
    ///     An interest-only class whose notional follows <paramref name="follows" /> (PayFrom Notional):
    ///     "reduces proportionately with GB".
    /// </summary>
    public TestDealBuilder WithNotionalClass(string name, string follows, double notional, double couponPct)
    {
        _deal.Tranches.Add(new Tranche
        {
            TrancheName = name,
            DealName = _deal.DealName,
            OriginalBalance = notional,
            Factor = 1.0,
            CouponType = "Fixed",
            FixedCoupon = couponPct,
            TrancheType = "Exchanged",
            CashflowType = "IO",
            ClassReference = name,
            FirstPayDate = _firstPayDate,
            FirstSettleDate = _firstSettleDate ?? _firstPayDate.AddMonths(-1),
            LegalMaturityDate = _firstPayDate.AddYears(10),
            StatedMaturityDate = _firstPayDate.AddYears(8),
            PayFrequency = 12,
            PayDelay = 0,
            PayDay = _firstPayDate.Day,
            DayCount = "30/360",
            BusinessDayConvention = "Following",
            HolidayCalendar = "Settlement",
            Deal = _deal
        });
        _deal.DealStructures.Add(new DealStructure
        {
            DealName = _deal.DealName,
            ClassGroupName = name,
            SubordinationOrder = 95,
            PayFrom = "Notional",
            ExchangableTranche = follows,
            GroupNum = "1"
        });
        return this;
    }

    public TestDealBuilder WithExpenseTranche(string name, double formulaAmount, int subOrder = 99,
        string? formula = null)
    {
        _deal.Tranches.Add(new Tranche
        {
            TrancheName = name,
            DealName = _deal.DealName,
            OriginalBalance = 0,
            Factor = 1.0,
            CouponType = "Formula", // as WaterfallController builds expense rows; "None" never compiles the formula
            TrancheType = "Offered",
            CashflowType = "Expense",
            ClassReference = name,
            FirstPayDate = _firstPayDate,
            FirstSettleDate = _firstSettleDate ?? _firstPayDate.AddMonths(-1),
            LegalMaturityDate = _firstPayDate.AddYears(10),
            StatedMaturityDate = _firstPayDate.AddYears(8),
            PayFrequency = 12,
            PayDay = _firstPayDate.Day,
            DayCount = "30/360",
            BusinessDayConvention = "Following",
            HolidayCalendar = "Settlement",
            CouponFormula = formula ?? formulaAmount.ToString("F2"),
            Deal = _deal
        });

        _deal.DealStructures.Add(new DealStructure
        {
            DealName = _deal.DealName,
            ClassGroupName = name,
            SubordinationOrder = subOrder,
            PayFrom = "Expense",
            GroupNum = "1"
        });

        return this;
    }

    public TestDealBuilder WithCertificateTranche(string name = "Certificates", int subOrder = 99,
        double originalBalance = 0)
    {
        _deal.Tranches.Add(new Tranche
        {
            TrancheName = name,
            DealName = _deal.DealName,
            OriginalBalance = originalBalance,
            Factor = 1.0,
            CouponType = "None",
            TrancheType = "Certificate",
            CashflowType = "PI",
            ClassReference = name,
            FirstPayDate = _firstPayDate,
            FirstSettleDate = _firstSettleDate ?? _firstPayDate.AddMonths(-1),
            LegalMaturityDate = _firstPayDate.AddYears(10),
            StatedMaturityDate = _firstPayDate.AddYears(8),
            PayFrequency = 12,
            PayDay = _firstPayDate.Day,
            DayCount = "30/360",
            BusinessDayConvention = "Following",
            HolidayCalendar = "Settlement",
            Deal = _deal
        });

        _deal.DealStructures.Add(new DealStructure
        {
            DealName = _deal.DealName,
            ClassGroupName = name,
            SubordinationOrder = subOrder,
            PayFrom = "Sequential",
            GroupNum = "1"
        });

        return this;
    }

    public TestDealBuilder WithOcTarget(double targetPct, double floorAmt)
    {
        _ocTargetConfig = new OcTargetConfig { TargetPct = targetPct, FloorAmt = floorAmt };
        return this;
    }

    public TestDealBuilder WithOcTarget(OcTargetConfig config)
    {
        _ocTargetConfig = config;
        return this;
    }

    public TestDealBuilder WithReinvestment(ReinvestmentConfig config)
    {
        _reinvestmentConfig = config;
        return this;
    }

    /// <summary>
    ///     Configures the CLO per-level OC/IC coverage cascade (senior→junior).
    /// </summary>
    public TestDealBuilder WithCoverageCascade(params CoverageLevelConfig[] levels)
    {
        _coverageCascade = levels.ToList();
        return this;
    }

    /// <summary>Configures a reinvestment-period interest diversion test.</summary>
    public TestDealBuilder WithInterestDiversion(InterestDiversionConfig config)
    {
        _interestDiversion = config;
        return this;
    }

    /// <summary>Configures a fee on the residual's distributions above a hurdle IRR.</summary>
    public TestDealBuilder WithPrincipalAfterNotes(PrincipalAfterNotesConfig config)
    {
        _principalAfterNotes = config;
        return this;
    }

    /// <summary>Configures Deferrable Notes: unpaid interest capitalized while a Priority Class is outstanding.</summary>
    public TestDealBuilder WithDeferrableNotes(params DeferrableNoteConfig[] notes)
    {
        _deferrableNotes = notes;
        return this;
    }

    public TestDealBuilder WithInterestFromPrincipal(params string[] names)
    {
        _interestFromPrincipal = names;
        return this;
    }

    public TestDealBuilder WithExpensesFromPrincipal(params string[] names)
    {
        _expensesFromPrincipal = names;
        return this;
    }

    public TestDealBuilder WithNotesWrittenDownToPool()
    {
        _writeNotesDownToPool = true;
        return this;
    }

    /// <summary>Ask the run for its cash ledger (<see cref="DealCashflows.CashLedger" />).</summary>
    public TestDealBuilder WithCashLedger()
    {
        _deal.ReportCashLedger = true;
        return this;
    }

    /// <summary>The WRITEDOWN step's size.</summary>
    public TestDealBuilder WithWritedownSize(WritedownSize size)
    {
        _writedownSize = size;
        return this;
    }

    /// <summary>The EXCESS_TURBO step states a target of zero.</summary>
    public TestDealBuilder WithExcessTurboToPool()
    {
        _excessTurboToPool = true;
        return this;
    }

    /// <summary>The deal states a WRITEUP step (graam-harmony#6199 D7).</summary>
    public TestDealBuilder WithWritesUp()
    {
        _writesUp = true;
        return this;
    }

    public TestDealBuilder WithExpensesAfterInterest(params string[] names)
    {
        _expensesAfterInterest = names;
        return this;
    }

    public TestDealBuilder WithIncentiveFee(IncentiveFeeConfig config)
    {
        _incentiveFee = config;
        return this;
    }

    /// <summary>
    ///     Adds a scheduled deal variable (e.g. the "ACPA" OC numerator) covering
    ///     [begin, end].
    /// </summary>
    public TestDealBuilder WithScheduledVariable(string name, double value,
        DateTime begin, DateTime end)
    {
        _deal.ScheduledVariables.Add(new ScheduledVariable
        {
            DealName = _deal.DealName,
            ScheduleVariableName = name,
            BeginDate = begin,
            EndDate = end,
            ValueNum = value,
            GroupNum = "1"
        });
        return this;
    }

    public TestDealBuilder WithPayRule(string name, string formula, string group = "GROUP_1")
    {
        _payRuleFormulas.Add((name, formula, group));
        return this;
    }

    /// <summary>
    /// Adds standard sequential waterfall rules for the given tranche names.
    /// </summary>
    /// <summary>
    ///     A dated termination trigger — the deal ends on <paramref name="date" /> and every
    ///     class still carrying balance is paid off (graam-harmony#4879).
    /// </summary>
    public TestDealBuilder WithDateTermination(DateTime date, bool mandatory = true,
        string name = "Termination", string? redemptionInterest = null)
    {
        _deal.DealTriggers.Add(new DealTrigger
        {
            DealName = _deal.DealName,
            TriggerName = name,
            TriggerType = "DATE_TERMINATION",
            IsMandatory = mandatory,
            TriggerParam = date.ToString("yyyy-MM-dd"),
            GroupNum = "1",
            RedemptionInterest = redemptionInterest,
        });
        return this;
    }

    /// <summary>
    ///     A clean-up call: the deal ends once the pool factor falls below <paramref name="pct" />%, or,
    ///     with <paramref name="callBasis" /> <c>Notes</c>, once the notes after a Payment Date's principal
    ///     are at or below <paramref name="pct" />% of the notes at issuance.
    /// </summary>
    public TestDealBuilder WithCleanUpTermination(double pct, string? redemptionInterest = null,
        string name = "CleanUp", string? callBasis = null, bool mandatory = true, string group = "1")
    {
        _deal.DealTriggers.Add(new DealTrigger
        {
            DealName = _deal.DealName,
            TriggerName = name,
            TriggerType = "COLLATERAL_VALUE",
            IsMandatory = mandatory,
            TriggerParam = pct.ToString(System.Globalization.CultureInfo.InvariantCulture),
            GroupNum = group,
            RedemptionInterest = redemptionInterest,
            CallBasis = callBasis,
        });
        return this;
    }

    /// <summary>
    ///     A formula trigger — <c>FORMULA_CONDITION</c> for a pass/fail test, <c>FORMULA_VALUE</c>
    ///     to record what an expression read on each Payment Date.
    /// </summary>
    public TestDealBuilder WithFormulaTrigger(string name, string formula, string type = "FORMULA_CONDITION")
    {
        _deal.DealTriggers.Add(new DealTrigger
        {
            DealName = _deal.DealName,
            TriggerName = name,
            TriggerType = type,
            TriggerFormula = formula,
            GroupNum = "1",
        });
        return this;
    }

    /// <summary>A minimum credit-enhancement test on <paramref name="classGroup" />.</summary>
    public TestDealBuilder WithCreditEnhancementTrigger(string name, double minimum, string classGroup)
    {
        _deal.DealTriggers.Add(new DealTrigger
        {
            DealName = _deal.DealName,
            TriggerName = name,
            TriggerType = "CREDIT_ENHANCEMENT",
            TriggerParam = minimum.ToString(System.Globalization.CultureInfo.InvariantCulture),
            TriggerParam2 = classGroup,
            GroupNum = "1",
        });
        return this;
    }

    /// <summary>
    ///     A pseudo class — a named aggregate over existing classes (<c>DealStructurePseudo</c>),
    ///     which the engine materializes as a <c>DynamicPseudoClass</c> with its own credit
    ///     support. The API does not map pseudo structures, so a builder deal is the only way a
    ///     test can reach that class's <c>CreditSupport(DateTime)</c> (#92).
    /// </summary>
    public TestDealBuilder WithPseudoClass(string name, params string[] memberClasses)
    {
        _deal.DealStructurePseudo.Add(new DealStructurePseudo
        {
            DealName = _deal.DealName,
            ClassGroupName = name,
            ExchangableClassList = string.Join(",", memberClasses)
        });
        return this;
    }

    public TestDealBuilder WithSequentialWaterfall(params string[] trancheNames)
    {
        var singles = string.Join(", ", trancheNames.Select(t => $"SINGLE('{t}')"));
        var reverseSingles = string.Join(", ", trancheNames.Reverse().Select(t => $"SINGLE('{t}')"));

        WithPayRule("InterestStruct", $"SET_INTEREST_STRUCT(SEQ({singles}))");
        WithPayRule("SchedStruct", $"SET_SCHED_STRUCT(SEQ({singles}))");
        WithPayRule("PrepayStruct", $"SET_PREPAY_STRUCT(SEQ({singles}))");
        WithPayRule("RecovStruct", $"SET_RECOV_STRUCT(SEQ({singles}))");
        WithPayRule("WritedownStruct", $"SET_WRITEDOWN_STRUCT(SEQ({reverseSingles}))");

        return this;
    }

    /// <summary>
    /// Adds waterfall rules with prorata interest and sequential principal.
    /// </summary>
    public TestDealBuilder WithProrataInterestSequentialPrincipal(
        string[] interestProrataTranches,
        string[] principalSeqTranches,
        string[]? writedownRevTranches = null)
    {
        var intProrata = string.Join("','", interestProrataTranches);
        var prinSingles = string.Join(", ", principalSeqTranches.Select(t => $"SINGLE('{t}')"));
        var wdTranches = writedownRevTranches ?? principalSeqTranches.Reverse().ToArray();
        var wdSingles = string.Join(", ", wdTranches.Select(t => $"SINGLE('{t}')"));

        WithPayRule("InterestStruct", $"SET_INTEREST_STRUCT(PRORATA('{intProrata}'))");
        WithPayRule("SchedStruct", $"SET_SCHED_STRUCT(SEQ({prinSingles}))");
        WithPayRule("PrepayStruct", $"SET_PREPAY_STRUCT(SEQ({prinSingles}))");
        WithPayRule("RecovStruct", $"SET_RECOV_STRUCT(SEQ({prinSingles}))");
        WithPayRule("WritedownStruct", $"SET_WRITEDOWN_STRUCT(SEQ({wdSingles}))");

        return this;
    }

    public (IDeal Deal, DealCashflows Cashflows) BuildAndRun(
        CollateralCashflows collateral,
        double rateValue = TestConstants.DefaultRate)
    {
        var deal = Build();
        var rateProvider = new ConstantTestRateProvider(rateValue);
        var anchorAbsT = DateUtil.CalcAbsT(_projectionDate);
        var assumps = DealLevelAssumptions.CreateConstAssumptions(_projectionDate, anchorAbsT, 0, 0, 0);
        var waterfallEngine = WaterfallFactory.GetWaterfall(deal.CashflowEngine);
        var firstProjDate = collateral.PeriodCashflows.First().CashflowDate;
        var cashflows = waterfallEngine.Waterfall(deal, rateProvider, firstProjDate, collateral,
            assumps, new TrancheAllocator());
        return (deal, cashflows);
    }

    public IDeal Build()
    {
        _deal.InterestTreatment = _interestTreatment;
        _deal.FirstPeriodCollateralPolicy = _firstPeriodCollateralPolicy;
        _deal.CollateralAccrualStartDate = _collateralAccrualStartDate;
        _deal.BalanceAtIssuance = _balanceAtIssuance > 0 ? _balanceAtIssuance : 100_000_000;

        if (_executionOrder != null)
            _deal.ExecutionOrder = _executionOrder;

        _deal.WaterfallOrder = _waterfallOrder;

        if (_ocTargetConfig != null)
            _deal.OcTargetConfig = _ocTargetConfig;

        if (_reinvestmentConfig != null)
            _deal.ReinvestmentConfig = _reinvestmentConfig;

        if (_coverageCascade != null)
            _deal.CoverageCascade = _coverageCascade;
        if (_incentiveFee != null)
            _deal.IncentiveFee = _incentiveFee;
        if (_expensesAfterInterest != null)
            _deal.ExpensesAfterInterest = _expensesAfterInterest;
        if (_expensesFromPrincipal != null)
            _deal.ExpensesFromPrincipal = _expensesFromPrincipal;
        _deal.WriteNotesDownToPool = _writeNotesDownToPool;
        _deal.WritedownSize = _writedownSize;
        _deal.ExcessTurboToPool = _excessTurboToPool;
        _deal.WritesUp = _writesUp;
        if (_principalAfterNotes != null)
            _deal.PrincipalAfterNotes = _principalAfterNotes;
        if (_deferrableNotes != null)
            _deal.DeferrableNotes = _deferrableNotes;
        if (_interestFromPrincipal != null)
            _deal.InterestFromPrincipal = _interestFromPrincipal;
        if (_interestDiversion != null)
            _deal.InterestDiversion = _interestDiversion;

        // Add pay rules
        for (var i = 0; i < _payRuleFormulas.Count; i++)
        {
            var (ruleName, formula, group) = _payRuleFormulas[i];
            _deal.PayRules.Add(new PayRule
            {
                DealName = _deal.DealName,
                RuleName = ruleName,
                ClassGroupName = group,
                Formula = formula,
                RuleExecutionOrder = i
            });
        }

        // Formulas are interpreted on demand; no pre-compilation step is needed.
        return _deal;
    }
}
