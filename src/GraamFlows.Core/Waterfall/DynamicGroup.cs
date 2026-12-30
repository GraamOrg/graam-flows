using GraamFlows.Objects.DataObjects;
using GraamFlows.Objects.TypeEnum;
using GraamFlows.RulesEngine;
using GraamFlows.Util;
using GraamFlows.Util.Collections;
using GraamFlows.Util.Functions;
using GraamFlows.Waterfall.MarketTranche;
using GraamFlows.Waterfall.Structures;

namespace GraamFlows.Waterfall;

public class DynamicGroup : IDealVariableProvider, IPayablesHost
{
    private readonly Dictionary<string, IPayable> _accrualPayables = new();
    private readonly Dictionary<string, DynamicClass> _classByName = new();
    private readonly Dictionary<string, List<DynamicClass>> _classesByNameOrTag = new();
    private readonly Dictionary<string, List<DynamicClass>> _classesByTag = new();
    private readonly Dictionary<string, object> _ruleVars = new();
    private readonly Dictionary<ITranche, IList<DynamicClass>> _subordinateClassesCache = new();

    public DynamicGroup(IFormulaExecutor formulaExecutor, DateTime firstProjDate, IDeal deal, string groupNum, double collatBalance) :
        this(null, formulaExecutor, firstProjDate, deal, groupNum, collatBalance)
    {
    }

    public DynamicGroup(DynamicGroup? parentGroup, IFormulaExecutor formulaExecutor, DateTime firstProjDate, IDeal deal,
        string groupNum, double collatBalance)
    {
        ExchPayables = new Dictionary<string, IPayable>();
        FormulaExecutor = formulaExecutor;
        TriggerResults = new List<TriggerResult>();
        FailedStickyTriggers = new HashSet<string>();
        FirstProjectionDate = firstProjDate;
        GroupNum = groupNum;
        Deal = deal;
        EarliestTerminationDate = DateTime.MaxValue;
        Initialize(parentGroup, collatBalance);
    }

    public DateTime FirstProjectionDate { get; }
    public IDeal Deal { get; }

    /// <summary>
    ///     The deal this group is a group of, once <see cref="Waterfall.DynamicDeal.AddGroup" /> adds it:
    ///     how a rule reads a class another group holds (<see cref="BeginBalanceByClassOrTag" />).
    /// </summary>
    public DynamicDeal? DynamicDeal { get; internal set; }
    public ICollection<DynamicClass> DynamicClasses => _classByName.Values;
    public string GroupNum { get; }
    public double BalanceAtIssuance { get; private set; }
    public double BeginningBalance { get; private set; }
    public IList<TriggerResult> TriggerResults { get; }
    public IFormulaExecutor FormulaExecutor { get; }
    public HashSet<string> FailedStickyTriggers { get; }
    public DynamicFundsAccount? FundsAccount { get; private set; }
    public double CollateralWac { get; set; }
    public double CollateralNetWac { get; set; }

    /// <summary>
    ///     This group's own collateral WAC and net WAC for the period. <see cref="CollateralWac" />
    ///     and <see cref="CollateralNetWac" /> are these when the group shares no class with another
    ///     (<see cref="HasCrossedGroups" /> false), and the whole deal's blend when it does. Blended,
    ///     a CMBS loan-specific certificate paid from one subordinate companion loan at 14% beside a
    ///     pool at 6.5% (WFCM 2025-5C7) earned the blend on both sides.
    /// </summary>
    public double GroupWac { get; set; }
    public double GroupNetWac { get; set; }
    public double BeginCollatBalance { get; set; }

    /// <summary>
    ///     Every group's collateral balance at the end of the collateral date being run: what a
    ///     deal-wide clean-up call (group "0") tests, the same for each group on a date.
    /// </summary>
    public double DealCollatBalance { get; set; }
    public bool HasCrossedGroups { get; private set; }

    /// <summary>
    ///     The period being run ends in a termination payoff (a Redemption Date): nothing is deferred
    ///     on it, because deferred interest is due and payable no later than the Redemption Date.
    /// </summary>
    internal bool Terminating { get; set; }
    public double CollateralBondRatio { get; set; }
    public DateTime EarliestTerminationDate { get; set; }

    /// <summary>
    ///     The first day of the group's first pay month: its own when the deal states each group's
    ///     (<see cref="IDeal.GroupFirstPayDates" />), else the deal's first tranche's.
    /// </summary>
    public DateTime FirstPayDate =>
        Deal.GroupFirstPayDates.TryGetValue(GroupNum, out var own)
            ? new DateTime(own.Year, own.Month, 1)
            : new DateTime(Deal.Tranches.First().FirstPayDate.Year, Deal.Tranches.First().FirstPayDate.Month, 1);

    /// <summary>
    /// The date from which collateral periods may be spent by the waterfall.
    ///
    /// Prefers the deal's stated <c>CollateralAccrualStartDate</c>. Falls back to
    /// <see cref="FirstPayDate"/>, which is derived from whichever tranche happens to be
    /// FIRST in the list — incidental, not stated, and the reason this override exists.
    /// </summary>
    public DateTime CollateralAccrualStart =>
        Deal.CollateralAccrualStartDate ?? FirstPayDate;

    /// <summary>
    ///     returns the classes which make up the group's balance
    /// </summary>
    public IList<DynamicClass>? DealClasses { get; private set; }

    /// <summary>
    ///     The notes paid outside the overcollateralization
    ///     (<see cref="ITranche.OutsideOvercollateralization" />), most senior first. Not in
    ///     <see cref="DealClasses" />, so not in <see cref="Balance" />. Empty on every other deal.
    /// </summary>
    public IList<DynamicClass> OutsideOvercollateralizationClasses { get; private set; } = new List<DynamicClass>();

    /// <summary>
    ///     A class with a principal balance of its own: not an interest-only class's notional, nor an
    ///     exchange, residual or certificate class.
    /// </summary>
    public bool HasOwnPrincipal(DynamicClass dynClass) =>
        DealClasses?.Contains(dynClass) == true || OutsideOvercollateralizationClasses.Contains(dynClass);


    /// <summary>
    ///     returns the classes which represent expenses
    /// </summary>
    public IList<DynamicClass> ExpenseClasses
    {
        get
        {
            var expenseClasses = DynamicClasses.Where(dynClass =>
                dynClass.DealStructure != null && dynClass.DealStructure.PayFromEnum == PayFromEnum.Expense).ToList();
            return expenseClasses;
        }
    }

    public IPayable? AccrualPayable { get; set; }
    public Dictionary<string, IPayable> ExchPayables { get; }

    public void SetVariable(string varName, object varValue)
    {
        _ruleVars[varName] = varValue;
    }

    public object GetVariableObj(string varName, DateTime? asOfDate = null)
    {
        // check rule vars first
        if (_ruleVars.TryGetValue(varName, out var ruleVar) && ruleVar != null) return ruleVar;

        // check deal vars
        var dealVar = Deal.DealVariables.FirstOrDefault(v =>
            v.VariableName.Equals(varName, StringComparison.InvariantCultureIgnoreCase));
        if (dealVar != null) return dealVar.VariableValue;

        // check scheduled variables
        if (asOfDate != null)
        {
            var schedVarFunc = ScheduledVariableIndex.Find(Deal, varName);
            if (schedVarFunc != null)
                return schedVarFunc.ValueAt(asOfDate.Value);
        }

        // check field values
        var dealFv = Deal.DealFieldFieldValueByName(GroupNum, varName);
        if (dealFv != null)
            return dealFv.ValueNum;

        return 0; // dont fail if variable not found
    }

    public double GetVariable(string varName, DateTime? asOfDate = null)
    {
        if (double.TryParse(GetVariableObj(varName, asOfDate).ToString(), out var dblVal))
            return dblVal;
        throw new Exception($"Variable {varName} is not numeric!");
    }

    /// <summary>
    ///     The period cashflow the group's principal is being paid from, set before each principal
    ///     step pays: what a <c>SUBGROUP_SPLIT</c> reads each subgroup's principal from.
    /// </summary>
    public PeriodCashflows? CurrentPeriodCashflows { get; set; }

    /// <summary>What the group's FIXED amounts have paid on the payment date being run.</summary>
    public FixedAmountLedger FixedAmounts { get; } = new();

    /// <summary>What is left of each of the group's Segments.</summary>
    public SegmentLedger Segments { get; } = new();

    public IPayable? ScheduledPayable { get; set; }
    public IPayable? PrepayPayable { get; set; }
    public IPayable? RecoveryPayable { get; set; }
    public IPayable? ReservePayable { get; set; }

    // Unified waterfall payables
    public IPayable? InterestPayable { get; set; }
    public IPayable? WritedownPayable { get; set; }
    public IPayable? ExcessPayable { get; set; }

    // OC turbo payables
    public IPayable? TurboPayable { get; set; }
    public IPayable? ReleasePayable { get; set; }

    // Cap Carryover payable (Private RMBS - WAC-capped interest shortfall payback)
    public IPayable? CapCarryoverPayable { get; set; }

    // Modification Loss Priority — an ORDERED, TYPED ladder rather than a payable, because its
    // rungs interleave two different effects (see ModificationLossLadder). Null on every deal
    // that states no such priority, which is every deal but agency CRT.
    public ModificationLossLadder? ModificationLossLadder { get; set; }

    // Where the collateral's prepayment penalties are paid (SET_PENALTY_STRUCT), or null for a
    // deal that allocates none.
    public PrepaymentPenaltyAllocation? PrepaymentPenaltyAllocation { get; set; }

    /// <summary>
    ///     Every Modification Loss Amount the ladder's NOTIONAL priorities have applied so far —
    ///     the running sum of what the MODIFICATION_LOSS step wrote off the junior classes'
    ///     Class Notional Amounts, through the last period that ran.
    ///
    ///     Agency CRT counts these in its loss tests: the Principal Loss Amount includes "the
    ///     amounts included in the first, third, fifth, eighth, ninth, eleventh and thirteenth
    ///     priorities" of the Modification Loss Priority, and the Cumulative Net Loss Percentage
    ///     is built on the Principal Loss Amount. `ccl` is the pool's own loss and never sees
    ///     them — the step runs inside the waterfall, after the pool's cashflows are fixed — so a
    ///     loss test written `ccl / ib` passes on a deal whose document says it has failed.
    ///     Exposed to formulas as `cum_mod_writedown` so the test can say `(ccl +
    ///     cum_mod_writedown) / ib`. Zero on every deal with no Modification Loss Priority.
    ///
    ///     Through the last period the step RAN. The tests run before the step, so on their own
    ///     these would arrive a Payment Date late; formulas read this plus
    ///     <see cref="PendingModificationWritedown" />, which is this period's amount planned
    ///     ahead of the tests.
    /// </summary>
    public double CumModificationWritedown { get; set; }

    /// <summary>
    ///     This period's notional modification write-down, computed before the triggers are
    ///     tested and cleared once the step applies it. Zero outside that window.
    /// </summary>
    public double PendingModificationWritedown { get; set; }

    /// <summary>Whether this period's pending amount came from a ladder (false in period one).</summary>
    public bool ModificationWritedownPlanned { get; set; }

    // Supplemental reduction payables
    public IPayable? SupplementalPayable { get; set; }
    public string? SupplementalCapVariable { get; set; }
    public List<string>? SupplementalOfferedTranches { get; set; }
    public List<string>? SupplementalSeniorTranches { get; set; }

    private void Initialize(DynamicGroup? parentGroup, double collatBalance = 0)
    {
        foreach (var dealStructure in Deal.DealStructures.Where(ds => ds.GroupNum == GroupNum || ds.GroupNum == "0"))
        {
            // A shared exchange class (an MX class of two groups' classes) is a view of them and
            // pays no group's collateral: the groups' own rates stand.
            if (dealStructure.GroupNum == "0" && dealStructure.PayFromEnum != PayFromEnum.Exchange)
                HasCrossedGroups = true;

            var classTranche = Deal.Tranches.SingleByName(
                t => t.TrancheName,
                dealStructure.ClassGroupName,
                $"DynamicGroup.Initialize (group '{GroupNum}'): dealStructure.ClassGroupName not found in Deal.Tranches");
            var dynamicTranches = Deal.Tranches.Where(tran => tran.ClassReference == dealStructure.ClassGroupName)
                .Select(tran =>
                    MarketTrancheFactory.GetDynamicMarketTranche(FormulaExecutor, this, tran, FirstProjectionDate));

            var parentClass = parentGroup?.ClassByName(classTranche.TrancheName);
            if (parentClass != null)
            {
                _classByName.Add(classTranche.TrancheName, parentClass);
                continue;
            }

            if (classTranche.TrancheTypeEnum == TrancheTypeEnum.CapFundsReserve)
                _classByName.Add(classTranche.TrancheName,
                    new DynamicFundsAccount(this, classTranche, dynamicTranches.ToList()));
            else
                _classByName.Add(classTranche.TrancheName,
                    new DynamicClass(this, classTranche, dynamicTranches.ToList()));
            EarliestTerminationDate = EarliestTerminationDate < classTranche.LegalMaturityDate
                ? classTranche.LegalMaturityDate
                : EarliestTerminationDate;
        }

        AddPseudoClasses();

        var issueBal = Deal.DealFieldFieldValueByName(GroupNum, "issue_bal");
        if (issueBal != null && issueBal.ValueNum > 0)
            BalanceAtIssuance = issueBal.ValueNum;
        else if (Deal.BalanceAtIssuance > 0)
            BalanceAtIssuance = Deal.BalanceAtIssuance;
        else
            BalanceAtIssuance = Deal.Assets.Where(asset => asset.GroupNum == GroupNum)
                .Sum(asset => asset.BalanceAtIssuance);

        var collatBalField = Deal.DealFieldFieldValueByName(GroupNum, "collat_balance");
        if (collatBalField != null)
            BeginningBalance = collatBalField.ValueNum;
        else if (collatBalance > 0)
            BeginningBalance = collatBalance;  // Use constructor parameter as fallback
        else
            BeginningBalance = Deal.Assets.Where(asset => asset.GroupNum == GroupNum)
                .Sum(asset => asset.CurrentBalance);
        
        // hash class tags
        _classesByTag.Clear();
        var classTags = Deal.DealStructures.Where(dc => dc.ClassTags != null).SelectMany(dc => dc.ClassTags.Split(','))
            .Distinct();
        foreach (var classTag in classTags)
            _classesByTag.Add(classTag,
                DynamicClasses.Where(dc => dc.DealStructure != null && dc.DealStructure.ContainsClassTag(classTag))
                    .ToList());

        // save deal classes
        var classes = DynamicClasses.Where(dc =>
            !dc.Tranche.IsPseudo &&
            !dc.IsExchangable() &&
            dc.Tranche.TrancheTypeEnum != TrancheTypeEnum.Exchanged &&
            dc.Tranche.TrancheTypeEnum != TrancheTypeEnum.CapFundsReserve &&
            dc.Tranche.TrancheTypeEnum != TrancheTypeEnum.ResidualInterest &&
            dc.Tranche.TrancheTypeEnum != TrancheTypeEnum.Certificate &&
            dc.DealStructure.PayFromEnum != PayFromEnum.ExcessServicing &&
            dc.DealStructure.PayFromEnum != PayFromEnum.Expense &&
            dc.DealStructure.PayFromEnum != PayFromEnum.Residual &&
            dc.DealStructure.PayFromEnum != PayFromEnum.Notional &&
            // The REMIC Residual (Class R) is non-economic — it is never a funded
            // note, so it must not count toward the note balance (which sets OC) or
            // expect coupon/principal. Excess principal/interest flows to the
            // Certificate (OC); the Residual only ever sees cash if something is
            // wrong, and even that active catch-all is deferred for now.
            dc.Tranche.CouponTypeEnum != CouponType.Residual &&
            dc.Tranche.CashflowTypeEnum != CashflowType.Expense &&
            dc.Tranche.CashflowTypeEnum != CashflowType.InterestOnly &&
            // A note paid outside the overcollateralization (Exeter's Class N) is not one of the
            // notes the pool stands against: the OC is measured on the notes without it.
            !dc.Tranche.OutsideOvercollateralization).ToList();
        DealClasses = classes;
        OutsideOvercollateralizationClasses = DynamicClasses
            .Where(dc => dc.Tranche.OutsideOvercollateralization)
            .OrderBy(dc => dc.DealStructure?.SubordinationOrder ?? 0)
            .ToList();

        FundsAccount = (DynamicFundsAccount)_classByName.Values.SingleOrDefault(dc =>
            dc.Tranche.TrancheTypeEnum == TrancheTypeEnum.CapFundsReserve ||
            dc.Tranche.TrancheTypeEnum == TrancheTypeEnum.OfferedCapFundsReserve);
    }

    private void AddPseudoClasses()
    {
        if (Deal.DealStructurePseudo == null)
            return;

        foreach (var pseudoStructure in Deal.DealStructurePseudo)
        {
            var dynClasses = pseudoStructure.ExchangableClassList.Split(',').Select(ClassByName).Where(dc => dc != null)
                .ToList();
            if (!dynClasses.Any())
                continue;
            var origBal = dynClasses.Sum(d => d.Tranche.OriginalBalance);
            var curBal = dynClasses.Sum(d => d.Balance);
            var factor = curBal / origBal;
            var pseudoTran = new Tranche(true)
            {
                Deal = Deal,
                DealName = Deal.DealName,
                TrancheName = pseudoStructure.ClassGroupName,
                OriginalBalance = origBal,
                Factor = factor,
                ClassReference = pseudoStructure.ClassGroupName
            };
            var tranches = Deal.Tranches.Where(tran => tran.ClassReference == pseudoStructure.ClassGroupName)
                .Select(tran =>
                    MarketTrancheFactory.GetDynamicMarketTranche(FormulaExecutor, this, tran, FirstProjectionDate));
            _classByName.Add(pseudoTran.TrancheName,
                new DynamicPseudoClass(this, pseudoTran, tranches.ToList(), dynClasses));
        }
    }

    public IList<DynamicClass> SubordinateClasses(ITranche tranche)
    {
        if (!_subordinateClassesCache.TryGetValue(tranche, out var subClassList))
        {
            var dealStructure = tranche.GetDealStructure();
            if (dealStructure == null)
            {
                _subordinateClassesCache[tranche] = new List<DynamicClass>();
                return _subordinateClassesCache[tranche];
            }

            if (dealStructure.PayFromEnum == PayFromEnum.Exchange)
            {
                var exClasses = dealStructure.ExchangableTranche.Split(",");
                var subClass = exClasses
                    .Select(@class => new { Class = @class, CreditSupp = ClassByName(@class)?.CreditSupport() })
                    .OrderBy(c => c.CreditSupp).FirstOrDefault();
                if (subClass != null && ClassByName(subClass.Class) != null)
                {
                    subClassList = SubordinateClasses(ClassByName(subClass.Class).Tranche);
                    _subordinateClassesCache[tranche] = subClassList;
                    return subClassList;
                }

                _subordinateClassesCache[tranche] = new List<DynamicClass>();
                return _subordinateClassesCache[tranche];
            }

            // An interest-only strip's balance is a NOTIONAL: #22 sets pool-referenced strips
            // to the pool balance every period so their interest and WAL compute. A notional
            // absorbs no loss, so it is not subordination. #22 excluded IO from `DealClasses`
            // for the same reason; this set was never brought along, and one pool-sized
            // notional inflated every senior class's subordinate balance and credit support
            // (#92).
            // A note paid outside the overcollateralization stands under no class: it is paid from
            // what the target leaves, so it is no one's subordination.
            subClassList = DynamicClasses.Where(d => !d.Tranche.IsPseudo &&
                                                     d.Tranche.CashflowTypeEnum != CashflowType.InterestOnly &&
                                                     !d.Tranche.OutsideOvercollateralization &&
                                                     d.DealStructure != null &&
                                                     d.DealStructure.SubordinationOrder >
                                                     dealStructure.SubordinationOrder &&
                                                     !d.IsExchangable() &&
                                                     (d.DealStructure.PayFromEnum == PayFromEnum.ProRata ||
                                                      d.DealStructure.PayFromEnum == PayFromEnum.Sequential ||
                                                      d.DealStructure.PayFromEnum == PayFromEnum.Rule)).ToList();
            _subordinateClassesCache[tranche] = subClassList;
            return _subordinateClassesCache[tranche];
        }

        return subClassList;
    }

    public IList<DynamicClass> SubordinateClasses(int subOrder)
    {
        // Same exclusion as the tranche overload above (#92). This overload has no PayFrom
        // filter, so without it EVERY pool-notional strip counted, not just one.
        return DynamicClasses.Where(d =>
            !d.Tranche.IsPseudo &&
            d.Tranche.CashflowTypeEnum != CashflowType.InterestOnly &&
            !d.Tranche.OutsideOvercollateralization &&
            d.DealStructure != null &&
            !d.IsExchangable() &&
            d.DealStructure.SubordinationOrder > subOrder &&
            d.DealStructure.ExchangableTranche == null).ToList();
    }
    

    public IEnumerable<DynamicClass> SeniorSequentialClass()
    {
        var seniorClasses = DynamicClasses.Where(dc =>
                !dc.Tranche.IsPseudo &&
                dc.DealStructure != null &&
                dc.Balance > 0 &&
                dc.DealStructure.PayFromEnum == PayFromEnum.Sequential)
            .OrderBy(dc => dc.DealStructure.SubordinationOrder)
            .ToList();

        if (!seniorClasses.Any())
            return seniorClasses;
        var order = seniorClasses.First().DealStructure.SubordinationOrder;

        var parents = seniorClasses.Where(dc =>
            dc.Balance > 0 &&
            dc.DealStructure.SubordinationOrder == order &&
            !dc.IsExchangable());

        var exchables = DynamicClasses.Where(p =>
                !p.Tranche.IsPseudo &&
                p.DealStructure != null &&
                p.IsExchangable() &&
                p.Balance > 0 &&
                parents.Select(parent => parent.Tranche.TrancheName).Contains(p.DealStructure.ExchangableTranche))
            .OrderBy(b => b.DealStructure.SubordinationOrder).ToList();

        if (exchables.Any())
        {
            var exchOrder = exchables.First().DealStructure.SubordinationOrder;
            return parents.Concat(exchables.Where(p => p.DealStructure.SubordinationOrder == exchOrder));
        }

        return parents;
    }

    public IEnumerable<DynamicClass> AccrualStructures()
    {
        var accrualClasses = DynamicClasses.Where(dc =>
            !dc.Tranche.IsPseudo &&
            dc.DealStructure != null &&
            dc.Balance > 0 &&
            dc.DealStructure.PayFromEnum == PayFromEnum.Accrual &&
            !dc.IsInPaymentPhase &&
            dc.Tranche.TrancheTypeEnum != TrancheTypeEnum.Exchanged);

        return accrualClasses;
    }

    public IEnumerable<DynamicClass> SubordinateClass()
    {
        var juniorClasses = DynamicClasses.Where(dc =>
                !dc.Tranche.IsPseudo &&
                dc.DealStructure != null &&
                dc.Balance > 0 &&
                !dc.IsExchangable() &&
                (dc.Tranche.CashflowTypeEnum == CashflowType.PrincipalAndInterest ||
                 dc.Tranche.CashflowTypeEnum == CashflowType.PrincipalOnly) &&
                dc.DealStructure.PayFromEnum != PayFromEnum.ExcessServicing)
            .OrderByDescending(dc => dc.DealStructure.SubordinationOrder).ToList();

        if (!juniorClasses.Any())
            return juniorClasses;
        var order = juniorClasses.First().DealStructure.SubordinationOrder;
        var parents = juniorClasses.Where(dc =>
            dc.Balance > 0 && dc.DealStructure.SubordinationOrder == order && !dc.IsExchangable());

        var exchables = DynamicClasses.Where(p =>
                !p.Tranche.IsPseudo &&
                p.DealStructure != null &&
                p.IsExchangable() &&
                p.Balance > 0)
            .Where(exch => parents.Select(p => p.Tranche.TrancheName).Contains(exch.DealStructure.ExchangableTranche))
            .OrderByDescending(b => b.DealStructure.SubordinationOrder).ToList();
        if (exchables.Any())
        {
            var exchOrder = exchables.First().DealStructure.SubordinationOrder;
            return parents.Concat(exchables.Where(p => p.DealStructure.SubordinationOrder == exchOrder));
        }

        return parents;
    }

    public IList<DynamicClass> ClassesByTag(string tagName)
    {
        if (_classesByTag.TryGetValue(tagName, out var classes))
            return classes;
        return new List<DynamicClass>();
    }

    public virtual double CreditSupport(string tagName)
    {
        var classesByTag = ClassesByTag(tagName).ToList();
        if (!classesByTag.Any())
            throw new DealModelingException(Deal.DealName,
                $"Attempting to retrieve credit support for class tag {tagName} but it doesn't exist");
        return classesByTag.Select(ct => ct.CreditSupport()).Max();
    }

    public virtual double BalanceByClassOrTag(string tagName)
    {
        var classes = ClassesByNameOrTag(tagName);
        if (!classes.Any())
            throw new DealModelingException(Deal.DealName,
                $"Attempting to retrieve balance for class tag {tagName} but it doesn't exist");
        return classes.Sum(c => c.Balance);
    }

    /// <summary>
    ///     The classes' balance at the beginning of the period. A name or tag of the list that is no
    ///     class or tag of this group is read from the deal's other groups (graam-flows#227): a deal
    ///     of two mortgage pools tests "the Senior Percentage of either pool" and "the Aggregate
    ///     Subordinate Percentage" on both pools' classes from each pool's group. Read before, it
    ///     summed to 0 for the other pool's classes with no error. Only the BEGINNING balance reads
    ///     across: it stands before any group pays the period, so the order the groups run in does
    ///     not move it (<see cref="BalanceByClassOrTag" />, the balance as it stands mid-period,
    ///     does depend on it and stays this group's). A name that is no class or tag of any group
    ///     is refused, as <see cref="BalanceByClassOrTag" /> refuses it.
    /// </summary>
    public virtual double BeginBalanceByClassOrTag(string tagName, DateTime cfDate)
    {
        var dynClasses = ClassesByNameOrTag(tagName);
        var own = dynClasses.Sum(dc => dc.GetCashflow(cfDate).BeginBalance);
        var unheld = tagName.Split(',').Select(item => item.Trim()).Where(item => item.Length > 0)
            .Where(item => !HoldsClassOrTag(item)).ToList();
        if (unheld.Count == 0)
            return own;

        var others = new List<DynamicClass>();
        foreach (var item in unheld)
        {
            var found = (DynamicDeal?.DynamicGroups ?? (ICollection<DynamicGroup>)Array.Empty<DynamicGroup>())
                .Where(g => !ReferenceEquals(g, this))
                .Where(g => g.HoldsClassOrTag(item))
                .SelectMany(g => g.ClassesByNameOrTag(item))
                .ToList();
            if (found.Count == 0)
                throw new DealModelingException(Deal.DealName,
                    $"BEGIN_BALANCE('{tagName}'): '{item}' is no class or class tag of group {GroupNum} " +
                    "or of any other group of the deal");
            others.AddRange(found);
        }

        return own + others.Distinct().Except(dynClasses).Sum(dc => dc.BeginBalanceAt(cfDate));
    }

    /// <summary>A class, tranche or class tag this group holds.</summary>
    internal bool HoldsClassOrTag(string item) =>
        ClassesByTag(item).Count > 0 || ClassByName(item) != null || DynamicClassByTrancheName(item) != null;

    public IEnumerable<DynamicClass> NextExchangableClass(DynamicClass dynamicClass)
    {
        var exchClasses = DynamicClasses
            .Where(dc =>
                !dc.Tranche.IsPseudo &&
                dc.DealStructure != null &&
                dc.Balance > 0 &&
                dc.DealStructure.ExchangableTranche == dynamicClass.Tranche.TrancheName)
            .OrderBy(dc => dc.DealStructure.SubordinationOrder).ToList();
        if (exchClasses.Any())
        {
            var order = exchClasses.First().DealStructure.SubordinationOrder;
            return exchClasses.Where(dc => dc.DealStructure.SubordinationOrder == order);
        }

        return exchClasses;
    }

    public IEnumerable<DynamicClass> SubordinateExchangableClass(DynamicClass dynamicClass)
    {
        var exchClasses = DynamicClasses
            .Where(dc =>
                !dc.Tranche.IsPseudo &&
                dc.DealStructure != null &&
                dc.Balance > 0 &&
                dc.DealStructure.ExchangableTranche == dynamicClass.Tranche.TrancheName)
            .OrderByDescending(dc => dc.DealStructure.SubordinationOrder).ToList();
        if (exchClasses.Any())
        {
            var order = exchClasses.First().DealStructure.SubordinationOrder;
            return exchClasses.Where(dc => dc.DealStructure.SubordinationOrder == order);
        }

        return exchClasses;
    }

    public double Balance()
    {
        var balance = DealClasses.Sum(dc => dc.Balance);
        return balance;
    }

    /// <summary>
    ///     The pool the notes are measured against at the end of the period: the collateral's
    ///     end-of-period balance and, on a deal whose losses are realized on liquidation
    ///     (<see cref="IDeal.LossesRealizedOnLiquidation" />), the defaulted loans still awaiting
    ///     liquidation (<see cref="PeriodCashflows.PendingLiquidationBalance" />). Such a loan is
    ///     still the trust's until its loss is struck. The one reading for everything that sets the
    ///     notes against the pool: an overPool write-down, the zero-target turbo, WRITEUP, the OC
    ///     target and its release, the reserve, the certificate and the rules' <c>collat_balance</c>,
    ///     <c>oc_amt</c> and <c>oc_pct</c>. Read apart, the turbo paid a loss out of excess before it
    ///     was realized and an OC test saw it a year early.
    /// </summary>
    public double PoolTheNotesStandAgainst(PeriodCashflows periodCf) =>
        periodCf.Balance + (Deal.LossesRealizedOnLiquidation ? periodCf.PendingLiquidationBalance : 0);

    
    /// <summary>
    ///     Opens the period for the certificate(s), before the period's triggers and pay rules
    ///     read them. A certificate's balance is the overcollateralization, the pool less the
    ///     notes, and <see cref="UpdateCertificateBalance" /> sets it at the END of each period.
    ///     Nothing set it at the start of the first one. A certificate is usually sent with no
    ///     balance, and then it ran its first period at zero: a release structure had nothing to
    ///     pay into, so that period's release was not paid by its step (since #161 it is paid to
    ///     the certificate at the end of the period); a write-down order that starts with the certificate found no balance there to take
    ///     the period's loss; and a credit-enhancement trigger read the classes above it as having
    ///     none. A certificate that stands at zero when a period opens is now opened at the
    ///     pool's opening balance less the notes. One sent with a balance keeps it, as before.
    ///     <paramref name="poolOpeningBalance" /> is the balance the Collection Period opened on:
    ///     its first month's, when months were folded or held into one distribution.
    /// </summary>
    public void OpenCertificateBalance(double poolOpeningBalance)
    {
        // Under 0.01, SetBalance holds the class at zero: notes over the pool open it at zero.
        var openingOc = poolOpeningBalance - Balance();
        foreach (var certClass in DynamicClasses.Where(dc =>
                     dc.Tranche.TrancheTypeEnum == TrancheTypeEnum.Certificate))
        {
            if (certClass.Balance < 0.01)
                certClass.SetBalance(openingOc);
        }
    }

    /// <summary>
    /// WARNING This code needs review. Balance updates and cashflow release from certificates should happens as part of the deal model.
    /// Updates Certificate tranche balance to reflect current OC.
    /// OC = Pool Balance - Note Balance
    /// </summary>
    public void UpdateCertificateBalance(double poolBalance, DateTime cashflowDate)
    {
        var certificateClasses = DynamicClasses
            .Where(dc => dc.Tranche.TrancheTypeEnum == TrancheTypeEnum.Certificate)
            .ToList();

        if (!certificateClasses.Any())
            return;

        var noteBalance = Balance();
        var ocBalance = Math.Max(0, poolBalance - noteBalance);

        // Distribute OC balance to certificate tranches (typically just one)
        foreach (var certClass in certificateClasses)
        {
            // Record the cashflow to track balance over time. The row keeps the BeginBalance it
            // was created with: a payment or a write-down creates it with the balance from before
            // it, and created here it takes the balance the period is closing from. Stamping it
            // here with the current balance, as this did, wrote the balance AFTER the period's
            // payments to the certificate, not the balance the period opened on.
            var cf = certClass.GetCashflow(cashflowDate);

            // The balance is set, and nothing is booked as paid. A fall in it is not cash: it is
            // the pool falling faster than the notes, by a loss as readily as by a release. What
            // the certificate is paid is what the steps pay it.
            certClass.SetBalance(ocBalance);
            cf.Balance = ocBalance;
        }
    }

    // ---- Notional (IO) balance tracking ----
    // An interest-only / excess-spread tranche (e.g. XS) carries a NOTIONAL
    // that tracks a reference balance — the pool — instead of amortizing via
    // the principal waterfall. Its balance can't be 0 or analytics (coupon %,
    // price, yield, WAL) divide by a zero face. We set the notional to the
    // pool balance: begin = pool begin BEFORE interest (so the effective
    // coupon reflects the excess spread on the pool), end = pool end AFTER
    // principal (so the notional amortizes with the pool, giving a real WAL).
    private IEnumerable<DynamicClass> NotionalClasses() =>
        // Pool-referenced IO strips only. A class-cut IO (PayFrom = Notional) already
        // amortizes off its ExchangableTranche reference bond via PayNotionalClasses —
        // excluding it here stops SettleNotionalBalances from clobbering that balance
        // back to the pool (#3691).
        // An exchange class whose notional follows stated classes amortizes off them in the
        // exchange pass (BaseStructure.PayExchangeables), so it is not reset to the pool either.
        DynamicClasses.Where(dc => dc.Tranche.CashflowTypeEnum == CashflowType.InterestOnly
                                   && dc.DealStructure?.PayFromEnum != PayFromEnum.Notional
                                   && string.IsNullOrEmpty(dc.DealStructure?.NotionalReference));

    public void InitNotionalBalances(double poolBeginBalance, DateTime cashflowDate)
    {
        // Set the per-TRANCHE balance (interest's effective coupon reads the
        // tranche cashflow's BeginBalance, not the class's).
        foreach (var ioClass in NotionalClasses())
        foreach (var dynTran in ioClass.DynamicTranches)
        {
            dynTran.SetBalance(poolBeginBalance);
            var cf = dynTran.GetCashflow(cashflowDate);
            cf.BeginBalance = poolBeginBalance;
            cf.Balance = poolBeginBalance;
        }
    }

    private DateTime? _notionalSettledOn;

    /// <summary>
    ///     True when <see cref="SettleNotionalBalances" /> has already set this class's balance to
    ///     the pool's end balance for <paramref name="cashflowDate" />. The exchange pass that
    ///     follows the group waterfall factors a strip paid off the group down with the pool; on a
    ///     strip the settle had already brought to the pool's end balance that was a second
    ///     reduction, and the strip's reported balance read pool end x pool factor. In the month a
    ///     pool's 30-year loans matured, an excess-servicing strip on a $1.0M remaining pool read
    ///     $14,965, and $1,005,575 the month after.
    /// </summary>
    public bool NotionalSettled(DynamicClass dynClass, DateTime cashflowDate) =>
        _notionalSettledOn == cashflowDate && NotionalClasses().Contains(dynClass);

    public void SettleNotionalBalances(double poolEndBalance, DateTime cashflowDate)
    {
        _notionalSettledOn = cashflowDate;
        foreach (var ioClass in NotionalClasses())
        foreach (var dynTran in ioClass.DynamicTranches)
        {
            var cf = dynTran.GetCashflow(cashflowDate);
            // The notional tracks the pool via the BALANCE schedule only. The IO
            // holder receives no principal cash (Principal stays 0): price/yield
            // run on interest alone, and WAL is derived from the balance change
            // (PrevBalance − Balance) when IsIo is set — market convention.
            dynTran.SetBalance(poolEndBalance);
            cf.Balance = poolEndBalance;
        }
    }

    public void Advance(DateTime cashflowDate)
    {
        foreach (var dynClass in DynamicClasses)
        {
            if (dynClass.Balance > 0)
                dynClass.Pay(cashflowDate, 0, 0);
        }
    }

    public void Lockout(DateTime cashflowDate, string classOrTag)
    {
        var lockoutClasses = ClassesByNameOrTag(classOrTag);
        if (!lockoutClasses.Any())
            throw new DealModelingException(Deal.DealName,
                $"Attempting to lockout class {classOrTag} but it doesn't exist");
        foreach (var dynClass in lockoutClasses)
            dynClass.Lockout(cashflowDate);
    }

    public IList<DynamicClass> ClassesByNameOrTag(string classOrTag)
    {
        if (!_classesByNameOrTag.TryGetValue(classOrTag, out var classesByNameOrTag))
        {
            var splitClassOrTag = classOrTag.Split(',').Select(item => item.Trim()).ToList();
            var classesByTag = splitClassOrTag.SelectMany(ClassesByTag).ToList();
            var classesByName = splitClassOrTag.Select(ClassByName).Where(dc => dc != null);
            classesByTag.AddRange(classesByName);
            var classesByTran = splitClassOrTag.Select(DynamicClassByTrancheName).Where(dc => dc != null);
            classesByTag.AddRange(classesByTran);
            classesByNameOrTag = classesByTag.Distinct().ToList();
            _classesByNameOrTag.Add(classOrTag, classesByNameOrTag);
        }

        return classesByNameOrTag;
    }

    public DynamicClass DynamicClassByTrancheName(string trancheName)
    {
        var dynamicClass =
            DynamicClasses.SingleOrDefault(dc => dc.DynamicTranches.Any(dt => dt.Tranche.TrancheName == trancheName));
        return dynamicClass;
    }

    public DynamicClass ClassByName(string trancheName)
    {
        _classByName.TryGetValue(trancheName, out var dynClass);
        return dynClass;
    }

    public IEnumerable<DynamicPseudoClass> ApplicablePseudoClasses(DynamicClass dynamicClass)
    {
        return DynamicClasses.OfType<DynamicPseudoClass>().Where(dc => dc.IsApplicableClass(dynamicClass));
    }

    public double CollateralFactor()
    {
        return Balance() / BalanceAtIssuance;
    }

    public void AddTriggerResult(DateTime cashflowDate, string triggerName, double requiredValue, double actualValue,
        bool passed)
    {
        var triggerResult = new TriggerResult(cashflowDate, GroupNum, triggerName, requiredValue, actualValue, passed);
        TriggerResults.Add(triggerResult);
    }

    public void ResetLockedOutClasses(DateTime cashflowDate)
    {
        foreach (var dynClass in DynamicClasses) dynClass.Lock(cashflowDate, false);
    }

    public void StartTrans(DateTime cfDate)
    {
        foreach (var dc in DynamicClasses)
            dc.StartTrans(cfDate);
    }

    public void CommitTrans()
    {
        foreach (var dc in DynamicClasses)
            dc.CommitTrans();
    }

    public void Rollback()
    {
        foreach (var dc in DynamicClasses)
            dc.Rollback();
    }

    public void SetAccrualPayableForAccrual(string className, IPayable payable)
    {
        _accrualPayables[className] = payable;
    }

    public IPayable GetAccrualPayable(string className)
    {
        _accrualPayables.TryGetValue(className, out var payable);
        return payable;
    }

    public void SetExchPayableForRemic(string remic, IPayable payable)
    {
        ExchPayables[remic] = payable;
    }
}