using GraamFlows.Objects.DataObjects;
using GraamFlows.Objects.TypeEnum;
using GraamFlows.Objects.Util;
using GraamFlows.RulesEngine;
using GraamFlows.Triggers;
using GraamFlows.Util;
using GraamFlows.Util.Calender.DayCounters;
using GraamFlows.Waterfall.MarketTranche;
using GraamFlows.Waterfall.Structures.PayableStructures;
using WfOrder = GraamFlows.Objects.TypeEnum.WaterfallOrderEnum;

namespace GraamFlows.Waterfall.Structures;

/// <summary>
///     Composable waterfall structure with step-based execution driven by ExecutionOrder.
///     Unlike UnifiedStructure, this structure:
///     - Uses ExecutionOrder from deal JSON to determine step sequence
///     - Pays interest via IPayable.PayInterest (no TrancheAllocator)
///     - Tracks available funds through the waterfall
///     Step types:
///     - EXPENSE: Pay deal expenses from available interest
///     - INTEREST: Interest distribution via InterestPayable
///     - PRINCIPAL_SCHEDULED: Scheduled principal via ScheduledPayable
///     - PRINCIPAL_UNSCHEDULED: Prepay principal via PrepayPayable
///     - PRINCIPAL_RECOVERY: Recovery principal via RecoveryPayable
///     - RESERVE: Reserve principal via ReservePayable
///     - WRITEDOWN: Loss allocation via WritedownPayable
///     - EXCESS: Excess cashflow via ExcessPayable
/// </summary>
public class ComposableStructure : BaseStructure
{
    // Per run: what the interest diversion test diverted, returned on the DealCashflows.
    private List<InterestDiversionResult> _interestDiversions = new();
    private CashLedger? _cashLedger;

    public override DealCashflows Waterfall(IDeal deal, IRateProvider rateProvider, DateTime firstProjectionDate,
        CollateralCashflows cashflows, IAssumptionMill assumps, ITrancheAllocator trancheAllocator)
    {
        // Groups that each start in their own month (graam-flows#255); null on every other deal.
        var groupStarts = GroupStarts.For(deal);
        groupStarts?.Validate(cashflows.PeriodCashflows);

        // Sort explicitly. `AlignStubPeriodsToPaySchedule` sorts as a side effect of
        // re-dating, but it is a no-op under Fold/Drop and for non-monthly deals — and the
        // waterfall IS order-sensitive (a date-descending tape gives a different answer),
        // so relying on that side effect made correctness depend on the policy.
        // Sorted AFTER the re-dating as well as before. Sorting only the input is not
        // enough: `AlignStubPeriodsToPaySchedule` rebuilds the list GROUP-MAJOR whenever any
        // group is re-dated, and the loop below groups by `CashflowDate` — which yields keys
        // in first-occurrence order, so a multi-group deal would walk dates out of sequence
        // even though the input was sorted.
        var periodCashflows = AlignStubPeriodsToPaySchedule(
                deal, groupStarts,
                cashflows.PeriodCashflows.OrderBy(pc => pc.CashflowDate).ToList())
            .OrderBy(pc => pc.CashflowDate)
            .ToList();
        var triggerMap = new Dictionary<string, IList<ITrigger>>();

        IFormulaExecutor formulaExecutor = new InterpreterExecutor(deal);
        var payRuleExecutor = new PayRuleExecutor(formulaExecutor, this);
        GuaranteedMaturity.Validate(deal);
        var dynDeal = new DynamicDeal(deal);
        var cashflowsBeforeFirstPay = new Dictionary<string, List<PeriodCashflows>>();
        // Every group that had collateral BEFORE the boundary, recorded whatever the policy
        // is, and removed when the group reaches a distribution. `cashflowsBeforeFirstPay`
        // cannot serve this: under Drop it is never populated, so a guard reading it is
        // blind to exactly the policy that discards on purpose — and "discard the stub" is
        // not "return no cashflows at all for a funded pool".
        var groupsAwaitingFirstPay = new Dictionary<string, (int Periods, double Value)>();

        // Get execution order from deal or use default (handle both null and empty list)
        var executionOrder = (deal.ExecutionOrder == null || !deal.ExecutionOrder.Any())
            ? GetDefaultExecutionOrder(deal)
            : deal.ExecutionOrder.ToList();

        var dealTerminated = false;
        // Groups redeemed by a call of their own while other groups run on (see CallEndsOnlyItsGroup).
        var redeemed = new HashSet<string>(StringComparer.Ordinal);
        _cashLedger = deal.ReportCashLedger ? new CashLedger() : null;
        _interestDiversions = new List<InterestDiversionResult>();
        _unpaidAfterInterest = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        _headShortfall = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        // A fee on the residual's distributions above a hurdle IRR (a CLO incentive management
        // fee). One per run: it carries the residual's running present value across periods.
        var incentiveFee = deal.IncentiveFee is { } incentiveCfg ? new IncentiveFeeHurdle(incentiveCfg, deal) : null;

        // The distribution calendar. Collateral is projected monthly; a deal that pays less often
        // collects over a multi-month Collection Period and distributes it on the Payment Date, so
        // the months between pay dates are HELD and spent together on the next one. A monthly deal
        // (every deal before this) never holds anything and runs exactly as before.
        var monthsPerPeriod = DistributionMonths(deal);
        var firstPayDate = deal.Tranches.FirstOrDefault()?.FirstPayDate ?? DateTime.MinValue;
        var lastDateByGroup = periodCashflows
            .GroupBy(pc => pc.GroupNum)
            .ToDictionary(g => g.Key, g => g.Max(pc => pc.CashflowDate));
        var heldUntilPayDate = new Dictionary<string, List<PeriodCashflows>>();
        // Per group: the previous distribution's Collection Period opening balance and net loss —
        // the next one's Fee Basis Amount.
        var previousPeriod = new Dictionary<string, (double Opening, double Loss)>();
        // Per group: defaulted principal awaiting liquidation (see PeriodCashflows.PendingLiquidationChange).
        var pendingLiquidation = new Dictionary<string, double>();
        var notesSettle = deal.Tranches
            .Where(t => t.CashflowTypeEnum != CashflowType.Expense && t.FirstSettleDate > DateTime.MinValue)
            .Select(t => t.AccrualStartOnPaymentDates())
            .DefaultIfEmpty(DateTime.MinValue)
            .Min();
        var notesSettleByGroup = groupStarts == null
            ? null
            : deal.GroupFirstPayDates.Keys.ToDictionary(g => g, g => deal.DealStructures
                .Where(ds => ds.PayFromEnum != PayFromEnum.Expense && (ds.GroupNum == g || ds.GroupNum == "0"))
                .SelectMany(groupStarts.TranchesOf).Where(t => t.FirstSettleDate > DateTime.MinValue)
                .Select(t => t.AccrualStartOnPaymentDates()).DefaultIfEmpty(notesSettle).Min(), StringComparer.Ordinal);
        var thirty360 = new Thirty360Us();
        var lastCollateralDate = periodCashflows.Count > 0 ? periodCashflows.Max(pc => pc.CashflowDate) : DateTime.MinValue;

        // Groups paid as accreting pass-throughs (graam-flows#208), and each one's IO Deferred Interest Amount.
        var passThroughs = (deal.AccretingPassThroughs ?? Array.Empty<AccretingPassThroughConfig>())
            .ToDictionary(c => c.GroupNum, StringComparer.Ordinal);
        var passThroughDia = new Dictionary<string, double>(StringComparer.Ordinal);
        var passThroughOriginal = new Dictionary<string, double>(StringComparer.Ordinal);

        ValidateLossStepCollateral(deal, periodCashflows);
        ValidateStatedGroupCollateral(deal, periodCashflows);
        PoolGroupInterest(deal, periodCashflows);

        // Every group the first collateral date carries is made before any of them runs it, in the
        // order the loop below would make them, so a rule in one group can read another group's
        // classes on the first Payment Date (graam-flows#227): made as the loop reached it, the
        // second group did not exist while the first ran. A group's triggers are still loaded
        // where it first runs.
        foreach (var first in periodCashflows.GroupBy(pc => pc.CashflowDate).Take(1)
                     .SelectMany(period => period.GroupBy(g => g.GroupNum)).Select(g => g.Single()))
            dynDeal.AddGroup(new DynamicGroup(dynDeal.DynamicGroups.LastOrDefault(), formulaExecutor,
                firstProjectionDate, deal, first.GroupNum,
                first.BeginBalance + first.AccumForbearance + first.ForbearanceLiquidated));

        // A group that starts after the deal's first month is made here too, and until it starts its
        // collateral stands at the balance it will open with: a deal-wide test or another group's rule
        // reads it as outstanding, not as absent.
        var waiting = new Dictionary<string, (DateTime Start, double Opening, PeriodCashflows Row)>(StringComparer.Ordinal);
        if (groupStarts != null)
            foreach (var first in periodCashflows.GroupBy(pc => pc.GroupNum).Select(g => g.First())
                         .Where(pc => dynDeal.GetGroup(pc.GroupNum) == null))
            {
                waiting[first.GroupNum] = (first.CashflowDate, first.BeginBalance, first);
                dynDeal.AddGroup(new DynamicGroup(dynDeal.DynamicGroups.LastOrDefault(), formulaExecutor,
                    firstProjectionDate, deal, first.GroupNum,
                    first.BeginBalance + first.AccumForbearance + first.ForbearanceLiquidated));
            }

        dynDeal.GroupsBySubgroup = periodCashflows.GroupBy(pc => pc.GroupNum)
            .SelectMany(g => g.SelectMany(pc => pc.Subgroups?.Keys ?? Enumerable.Empty<string>()).Distinct()
                .Select(s => (Subgroup: s, Group: g.Key)))
            .ToLookup(s => s.Subgroup, s => s.Group, StringComparer.Ordinal);

        foreach (var dated in periodCashflows.GroupBy(pc => pc.CashflowDate))
        {
            if (dealTerminated)
                break;

            // A redeemed group's collateral has left the deal: no test, rate or class reads it again. A
            // date only redeemed groups carry is passed over: another group's own dates may follow it.
            var period = redeemed.Count == 0
                ? dated
                : dated.Where(pc => !redeemed.Contains(pc.GroupNum)).GroupBy(pc => pc.CashflowDate).SingleOrDefault();
            if (period == null)
                continue;

            foreach (var started in waiting.Where(w => w.Value.Start <= period.Key).Select(w => w.Key).ToList())
                waiting.Remove(started);
            var waitingBalance = waiting.Values.Sum(w => w.Opening);

            // Each group's collateral as its distribution opens, before any group runs the date,
            // so a rule can read another pool's (graam-flows#227): a held Collection Period opens
            // at its first month, as the group's own `begin_balance` does below.
            var collatOpenings = period.GroupBy(p => p.GroupNum).ToDictionary(g => g.Key,
                g => heldUntilPayDate.TryGetValue(g.Key, out var heldBefore) && heldBefore.Count > 0
                    ? heldBefore[0].BeginBalance
                    : g.Single().BeginBalance);
            foreach (var (group, w) in waiting)
                collatOpenings[group] = w.Opening;
            dynDeal.CollatOpenings = collatOpenings;
            // A subgroup's net WAC is struck on the month's own row, as the group's is below.
            var collatRows = period.ToDictionary(p => p.GroupNum);
            foreach (var (group, w) in waiting)
                collatRows[group] = w.Row;
            dynDeal.CollatRows = collatRows;

            // Compute collateral WAC
            var totalBeginBalance = period.Sum(p => p.BeginBalance);
            var collatWac = totalBeginBalance > 0
                ? period.Sum(p => p.Interest) / totalBeginBalance * 1200
                : 0;
            var collatNetWac = totalBeginBalance > 0
                ? period.Sum(p => p.NetInterest) / totalBeginBalance * 1200
                : 0;

            // Accumulate the adjusted per-group cashflows and trigger results for
            // this period so the exchangeable / notional overlay can run after all
            // groups' primary distribution completes (ported from MutableStructure).
            var periodCfList = new List<PeriodCashflows>();
            var periodTriggerValues = new List<TriggerValue>();

            foreach (var periodCfGroup in period.GroupBy(g => g.GroupNum))
            {
                var periodCf = periodCfGroup.Single();
                var dynGroup = dynDeal.GetGroup(periodCf.GroupNum);

                if (!triggerMap.ContainsKey(periodCf.GroupNum))
                {
                    var collatBal = periodCf.BeginBalance + periodCf.AccumForbearance + periodCf.ForbearanceLiquidated;
                    if (dynGroup == null)
                    {
                        dynGroup = new DynamicGroup(dynDeal.DynamicGroups.LastOrDefault(), formulaExecutor,
                            firstProjectionDate, deal, periodCf.GroupNum, collatBal);
                        dynDeal.AddGroup(dynGroup);
                    }

                    var triggerList = deal.DealTriggers.LoadTriggers(deal, assumps, dynGroup.GroupNum,
                        periodCashflows.Where(p => p.GroupNum == periodCf.GroupNum));
                    var trancheBal = dynGroup.Balance();
                    var ratio = trancheBal / collatBal;
                    dynGroup.CollateralBondRatio = ratio;
                    triggerMap.Add(periodCf.GroupNum, triggerList);
                }

                dynGroup.GroupWac = periodCf.BeginBalance > 0
                    ? periodCf.Interest / periodCf.BeginBalance * 1200
                    : 0;
                dynGroup.GroupNetWac = periodCf.BeginBalance > 0
                    ? periodCf.NetInterest / periodCf.BeginBalance * 1200
                    : 0;
                // A group that shares no class with another (no group "0" structure) is its own
                // deal: its classes are paid only from its own collateral, so `collat_*` is that
                // collateral's rate. A group holding a shared class keeps the whole deal's blend
                // (GSMS 2017-GS8's Asset Group 2). With one group the two are the same number.
                dynGroup.CollateralWac = dynGroup.HasCrossedGroups ? collatWac : dynGroup.GroupWac;
                dynGroup.CollateralNetWac = dynGroup.HasCrossedGroups ? collatNetWac : dynGroup.GroupNetWac;
                dynGroup.BeginCollatBalance = periodCf.BeginBalance;
                dynGroup.DealCollatBalance = period.Sum(p => p.Balance) + waitingBalance;

                var triggers = triggerMap[dynGroup.GroupNum];
                var adjPeriodCf = AdjustPeriodCashflows(dynGroup, periodCf);

                // Collateral periods dated before the first distribution. A deal's cut-off
                // normally precedes its closing, so there is usually more than one; whether
                // the waterfall may spend them is a modelling choice, not a fact.
                //   Align — re-date onto the pay schedule, and FOLD whatever the re-dating
                //           could not reach. It is monthly-only, and it re-dates onto the
                //           first pay date rather than a stated CollateralAccrualStartDate,
                //           so periods survive it on any quarterly or semi-annual deal and
                //           on any deal that states a later boundary. Gating the fold on
                //           `== Fold` discarded exactly those — Align became Drop for every
                //           non-monthly deal, taking 4,474,457.84 of a 100M quarterly pool
                //           and 8,748,707.96 of a semi-annual one, written down nowhere.
                //   Fold  — accumulate into the first distribution (historical behaviour)
                //   Drop  — exclude them; the first distribution spends one period
                // The boundary is the deal's stated CollateralAccrualStartDate when given,
                // else the derived first-of-month of the first tranche's FirstPayDate.
                if (periodCf.CashflowDate < dynGroup.CollateralAccrualStart)
                {
                    // Counted for every policy. The VALUE is everything the period would
                    // have delivered — scheduled and unscheduled principal, recoveries
                    // (which fund PRINCIPAL_RECOVERY and are principal), and interest — so
                    // the diagnostic cannot report "0.00" while a million of recoveries is
                    // stranded.
                    var prior = groupsAwaitingFirstPay.TryGetValue(periodCf.GroupNum, out var got)
                        ? got
                        : (Periods: 0, Value: 0.0);
                    groupsAwaitingFirstPay[periodCf.GroupNum] = (
                        prior.Periods + 1,
                        prior.Value + periodCf.ScheduledPrincipal + periodCf.UnscheduledPrincipal
                            + periodCf.RecoveryPrincipal + periodCf.Interest);

                    if (deal.FirstPeriodCollateralPolicyEnum == FirstPeriodCollateralPolicyEnum.Drop &&
                        StatesALossField(deal))
                        throw new DealModelingException(deal.DealName,
                            NotSupportedWithLossFields(deal) +
                            $"firstPeriodCollateralPolicy Drop, which leaves out the collateral period of " +
                            $"{periodCf.CashflowDate:MM/dd/yyyy}. The pool falls by that period's principal and " +
                            "the notes are not paid it, so it would be written down as a loss. Use Align or Fold.");

                    if (deal.FirstPeriodCollateralPolicyEnum != FirstPeriodCollateralPolicyEnum.Drop)
                    {
                        if (!cashflowsBeforeFirstPay.ContainsKey(periodCf.GroupNum))
                            cashflowsBeforeFirstPay[periodCf.GroupNum] = new List<PeriodCashflows>();
                        cashflowsBeforeFirstPay[periodCf.GroupNum].Add(periodCf);
                    }
                    else
                    {
                        // A dropped month's flows are left out, but a loan that defaulted in it is
                        // still awaiting liquidation: its liquidation, in a month that is kept,
                        // takes it back out. Dropped with the month, the pending balance went
                        // negative there and the notes were written down by it a second time.
                        pendingLiquidation[periodCf.GroupNum] =
                            pendingLiquidation.GetValueOrDefault(periodCf.GroupNum) + periodCf.PendingLiquidationChange;
                    }

                    continue;
                }

                groupsAwaitingFirstPay.Remove(periodCf.GroupNum);

                // Not a distribution month: hold the collateral for the next Payment Date. The
                // tape's last date always distributes, so a projection that ends mid-period is
                // spent rather than stranded.
                if (monthsPerPeriod > 1
                    && !PayCalendar.IsPayMonth(periodCf.CashflowDate, firstPayDate, monthsPerPeriod)
                    && periodCf.CashflowDate < lastDateByGroup[periodCf.GroupNum])
                {
                    if (!heldUntilPayDate.TryGetValue(periodCf.GroupNum, out var held))
                        heldUntilPayDate[periodCf.GroupNum] = held = new List<PeriodCashflows>();
                    if (cashflowsBeforeFirstPay.Remove(periodCf.GroupNum, out var preBoundary))
                        held.AddRange(preBoundary);
                    held.Add(periodCf);
                    continue;
                }

                // The deal's collateral ends between Payment Dates: its last collections are
                // distributed on the NEXT Payment Date, as a Collection Period's are, and the notes
                // accrue to it — not on the collateral's last month, an off-calendar date a
                // quarterly deal never pays on.
                if (monthsPerPeriod > 1
                    && periodCf.CashflowDate == lastCollateralDate
                    && !PayCalendar.IsPayMonth(periodCf.CashflowDate, firstPayDate, monthsPerPeriod)
                    && firstPayDate > DateTime.MinValue)
                {
                    var next = firstPayDate;
                    while (next < periodCf.CashflowDate)
                        next = next.AddMonths(monthsPerPeriod);
                    adjPeriodCf.CashflowDate = next;
                }

                if (heldUntilPayDate.Remove(periodCf.GroupNum, out var heldCfs))
                {
                    foreach (var heldCf in heldCfs)
                        adjPeriodCf.Add(heldCf);
                    // The Collection Period OPENS at its earliest month: that is the balance a
                    // fee struck on "the Fee Basis Amount at the beginning of the Collection
                    // Period" reads, and the one interest-coverage is measured against.
                    adjPeriodCf.BeginBalance = heldCfs[0].BeginBalance;
                    dynGroup.BeginCollatBalance = adjPeriodCf.BeginBalance;
                    adjPeriodCf.CollateralMonths += heldCfs.Count;
                }

                var periodOpening = adjPeriodCf.BeginBalance; // a held period already opened at its first month
                if (cashflowsBeforeFirstPay.ContainsKey(periodCf.GroupNum))
                {
                    foreach (var prevCf in cashflowsBeforeFirstPay[periodCf.GroupNum])
                        adjPeriodCf.Add(prevCf);
                    adjPeriodCf.CollateralMonths += cashflowsBeforeFirstPay[periodCf.GroupNum].Count;
                    if (cashflowsBeforeFirstPay[periodCf.GroupNum].Count > 0)
                        periodOpening = cashflowsBeforeFirstPay[periodCf.GroupNum][0].BeginBalance;
                    cashflowsBeforeFirstPay.Remove(periodCf.GroupNum);
                }

                // A group paid as an accreting pass-through is paid by that step alone (validated: it states
                // no other), on this Distribution Date's collateral, then closes the period as any group.
                if (passThroughs.TryGetValue(periodCf.GroupNum, out var passThrough))
                {
                    AccretingPassThroughPeriod.Run(deal, dynGroup, passThrough, adjPeriodCf, rateProvider,
                        passThroughDia, passThroughOriginal,
                        pcf => formulaExecutor.Reset(null, new List<TriggerValue>(), dynGroup, pcf, dynGroup.DynamicClasses));
                    dynGroup.Advance(adjPeriodCf.CashflowDate);
                    periodCf.EffectiveWac = adjPeriodCf.EffectiveWac;
                    periodCfList.Add(adjPeriodCf);
                    continue;
                }

                // The Fee Basis Amount at the beginning of the Collection Period. When a period
                // opens, the previous period's principal collections are still in the collection
                // account (they are paid or reinvested on its Payment Date, after this period
                // begins), so the basis is the previous period's opening balance less what it lost
                // — not this period's pool, which had already paid that principal away. Measured
                // against a reference model's fees on a reinvesting CLO: within 0.02% of the basis
                // every period; struck on this period's pool, the amortisation years ran a quarter
                // early and the managers' fees ~6% light.
                // Its Interest Accrual Period on 30/360: whole months between Payment Dates (the
                // `period_months` fallback), but the first runs from the notes' settlement date —
                // a 207-day stub is not seven months.
                if (previousPeriod.TryGetValue(periodCf.GroupNum, out var prevPeriod))
                {
                    adjPeriodCf.FeeBasis = prevPeriod.Opening - prevPeriod.Loss;
                }
                else
                {
                    // Once per group, before its first period moves a balance.
                    ValidateStartWrittenDown(deal, dynGroup);
                    adjPeriodCf.FeeBasis = periodOpening;
                    var settled = notesSettleByGroup?.GetValueOrDefault(periodCf.GroupNum, notesSettle) ?? notesSettle;
                    if (settled > DateTime.MinValue && settled < adjPeriodCf.CashflowDate)
                        adjPeriodCf.PeriodYears30360 = thirty360.YearFraction(settled, adjPeriodCf.CashflowDate);
                }

                previousPeriod[periodCf.GroupNum] = (periodOpening, adjPeriodCf.CollateralLoss);

                // After the held and pre-boundary months are folded in, so every month's change is
                // counted once.
                var pendingAtOpen = pendingLiquidation.GetValueOrDefault(periodCf.GroupNum);
                var pendingAtClose = pendingAtOpen + adjPeriodCf.PendingLiquidationChange;
                // The group's collateral ends here: a loan still awaiting liquidation is liquidated
                // now with nothing recovered, as the asset engine liquidates a default whose
                // recovery falls past its horizon. Left pending (a posted stream that stops before
                // t + lag), its loss was never realized and the notes stood over it at the end.
                if (deal.LossesRealizedOnLiquidation && periodCf.CashflowDate == lastDateByGroup[periodCf.GroupNum]
                    && Math.Abs(pendingAtClose) > 0.005)
                {
                    adjPeriodCf.PendingLiquidationChange -= pendingAtClose;
                    pendingAtClose = 0;
                }
                pendingLiquidation[periodCf.GroupNum] = pendingAtClose;
                adjPeriodCf.PendingLiquidationBalance = pendingAtClose;

                // The certificate opens the period before its triggers and pay rules read it, on
                // the balance the Collection Period opened with (and the loans then awaiting
                // liquidation, on a deal that realizes losses on liquidation).
                dynGroup.OpenCertificateBalance(periodOpening +
                                                (deal.LossesRealizedOnLiquidation ? pendingAtOpen : 0));

                // This Payment Date's modification write-down, before the tests read it: the
                // step that applies it runs after them (see PlanModificationWritedown).
                // The group's tranches are read only by a group with a Modification Loss Priority.
                dynGroup.PendingModificationWritedown = PlanModificationWritedown(deal, dynGroup,
                    rateProvider, adjPeriodCf,
                    dynGroup.ModificationLossLadder is { Rungs.Count: > 0 }
                        ? dynGroup.DynamicClasses.SelectMany(dc => dc.DynamicTranches).ToList()
                        : new List<DynamicTranche>(),
                    ExcessSpreadFirstLoss(deal, executionOrder));

                // Test triggers and record results. Termination is deferred — ComposableStructure
                // runs the waterfall first (interest on begin balance) then terminates after.
                var triggerValues = TestAndRecordTriggers(dynGroup, triggers, adjPeriodCf);
                var terminated = triggerValues.Any(tv =>
                    tv.TriggerResultType == TriggerValueType.Executer &&
                    tv.TriggerExecuter?.TriggerExecType == TriggerExecutionType.Terminate);

                // Execute pay rules - this sets up the payable structures
                ExecutePayRules(deal, dynGroup, payRuleExecutor, triggerValues, adjPeriodCf);

                // Validate required payables are set
                ValidateRequiredPayables(deal, dynGroup, executionOrder);

                // Run composable waterfall period (interest accrues on begin balance even if terminating)
                dynGroup.Terminating = terminated;
                RunComposablePeriod(deal, rateProvider, dynGroup, adjPeriodCf, triggerValues, formulaExecutor, payRuleExecutor, executionOrder);

                // A clean-up call stated on the notes ("the principal amount of the notes on that
                // payment date will be 10% or less of the initial principal amount") reads them
                // after this Payment Date's principal: the test above read them as the previous
                // Payment Date left them, one Payment Date late. Tested again here, it ends the deal
                // on the Payment Date whose principal brings the notes to the threshold.
                if (!terminated)
                {
                    var notesCalls = (triggers ?? Array.Empty<ITrigger>()).Where(CollateralValueTerminationTrigger.IsNotesCall).ToList();
                    if (notesCalls.Count > 0)
                    {
                        var afterPrincipal = TestAndRecordTriggers(dynGroup, notesCalls, adjPeriodCf);
                        if (afterPrincipal.Any(tv =>
                                tv.TriggerResultType == TriggerValueType.Executer &&
                                tv.TriggerExecuter?.TriggerExecType == TriggerExecutionType.Terminate))
                        {
                            terminated = true;
                            triggerValues = afterPrincipal;
                        }
                    }
                }

                // Apply deferred termination: pay off all remaining balances. The period's
                // write-down is NOT re-applied — `RunComposablePeriod` above already ran the
                // WRITEDOWN step off the same `WritedownAmt`, and applying it twice consumes
                // the balance the payoff is meant to redeem (graam-harmony#4879).
                if (terminated)
                {
                    var cashBeforePayoff = _cashLedger != null
                        ? CashRecorded(dynGroup, adjPeriodCf.CashflowDate)
                        : 0.0;
                    ExecuteTermination(dynGroup, adjPeriodCf, applyWritedown: false,
                        redemptionInterest: RedemptionInterestOf(triggerValues));
                    if (_cashLedger != null)
                    {
                        // The payoff redeems the classes out of the pool's remaining balance, which
                        // never enters the running totals: it is entered as collected and as paid.
                        var payoff = CashRecorded(dynGroup, adjPeriodCf.CashflowDate) - cashBeforePayoff;
                        _cashLedger.Collect(payoff);
                        _cashLedger.Record("TERMINATION", adjPeriodCf.CashflowDate, payoff, payoff);
                    }

                    if (CallEndsOnlyItsGroup(deal, dynDeal, dynGroup, triggerValues))
                        redeemed.Add(dynGroup.GroupNum);
                    else
                        dealTerminated = true;
                }

                PayPenaltiesAfterPayments(dynGroup, adjPeriodCf);

                // After every step AND any termination payoff: everything the residual received on
                // this Payment Date is on its cashflow, so the hurdle splits all of it.
                incentiveFee?.Apply(dynGroup, adjPeriodCf.CashflowDate);

                dynGroup.Advance(adjPeriodCf.CashflowDate);
                periodCf.EffectiveWac = adjPeriodCf.EffectiveWac;

                periodTriggerValues.AddRange(triggerValues);
                periodCfList.Add(adjPeriodCf);
            }

            // A date on which every group was held distributed nothing, so there is nothing for
            // the overlay to mirror. Scoped to non-monthly deals so a monthly deal's pre-boundary
            // dates run exactly as before.
            if (monthsPerPeriod > 1 && periodCfList.Count == 0)
                continue;

            // MACR / exchangeable + notional overlay (ported from MutableStructure).
            // After every group's primary distribution for this period, derive the
            // exchangeable (combined / recombinable) classes and notional classes as
            // proportional views of their component tranches' cashflows. These classes
            // have PayFrom=Exchange/Notional and are excluded from the cash-consuming
            // DealClasses, so they mirror — never double-count — the primaries.
            // A group that has not started pays nothing yet, so its overlay classes have no row either.
            var periodDynGroups = groupStarts == null
                ? dynDeal.DynamicGroups.ToList()
                : dynDeal.DynamicGroups.Where(g => g.CollateralAccrualStart <= period.Key && !waiting.ContainsKey(g.GroupNum))
                    .ToList();
            PayExchangeables(period.Key, periodDynGroups, periodCfList, out _, rateProvider);
            PayExchangeableStructures(period.Key, periodCfList, periodDynGroups, payRuleExecutor, periodTriggerValues);
            PayNotionalClasses(period.Key, periodDynGroups, periodCfList);
        }

        if (waiting.Count > 0)
            throw new DealModelingException(deal.DealName,
                $"The deal was terminated before group(s) {string.Join(", ", waiting.Keys)} reached their first Payment " +
                "Date (groupFirstPayDates), so their classes would be paid nothing. Terminate on or after it.");

        // A group with collateral before the boundary that never reaches a distribution
        // delivers NOTHING — under Fold/Align the accumulator is silently discarded when it
        // goes out of scope, and under Drop the periods were dropped by design and no
        // distribution follows to make up for it. Either way the answer is an empty
        // cashflow set for a funded pool, with no error and no writedown. Reachable via a
        // CollateralAccrualStartDate past the end of the tape (100% of the pool), and via a
        // FirstPayDate past it on a deal the re-dating does not cover.
        //
        // Failing loud rather than guessing where the money should go: the engine cannot
        // know whether the caller meant a later boundary or a longer tape.
        if (groupsAwaitingFirstPay.Count > 0)
        {
            var stranded = groupsAwaitingFirstPay
                .OrderBy(kv => kv.Key)
                .Select(kv => $"group {kv.Key}: {kv.Value.Periods} period(s), "
                            + $"{kv.Value.Value:N2} of principal and interest");
            throw new InvalidOperationException(
                "Collateral dated before the first distribution never reached one — no "
                + "period in the group falls on or after CollateralAccrualStart "
                + $"({string.Join("; ", stranded)}). Those periods are paid to nobody and "
                + "written down nowhere, so the deal would return no cashflows for a funded "
                + "pool. Check CollateralAccrualStartDate and FirstPayDate against the "
                + "collateral's last period.");
        }

        var dealCashflows = dynDeal.DynamicGroups.CreateDealCashflows(cashflows, assumps);
        dealCashflows.InterestDiversions = _interestDiversions;
        dealCashflows.CashLedger = _cashLedger;
        return dealCashflows;
    }

    /// <summary>
    ///     Whether the termination <paramref name="group" /> just took redeems its own classes only, and
    ///     the other groups run on to theirs: STACR 2019-FTR3 redeems each Reference Pool's class on "the
    ///     Payment Date in which the aggregate UPB of the Reference Obligations is less than or equal to
    ///     10% of the Cut-off Date Balance of the Corresponding Reference Pool", and its four pools reach
    ///     that months apart. So it does when every group states a call of that kind for itself and the
    ///     groups share no class paid from collateral. "Of that kind" is the same trigger type, and all
    ///     mandatory or all optional. A call stated for the deal (group "0"), or for one
    ///     group of a deal whose others state none, ends the deal, as every call did before.
    /// </summary>
    private static bool CallEndsOnlyItsGroup(IDeal deal, DynamicDeal dynDeal, DynamicGroup group,
        IEnumerable<TriggerValue> triggerValues)
    {
        if (dynDeal.DynamicGroups.Count < 2 || dynDeal.DynamicGroups.Any(g => g.HasCrossedGroups))
            return false;

        var fired = triggerValues.Where(tv => tv.TriggerResultType == TriggerValueType.Executer &&
                                              tv.TriggerExecuter?.TriggerExecType == TriggerExecutionType.Terminate)
            .Select(tv => tv.TriggerName).ToHashSet(StringComparer.Ordinal);
        var calls = deal.DealTriggers.Where(t => fired.Contains(t.TriggerName) &&
                                                 (t.GroupNum == group.GroupNum || TriggerExtensions.IsDealWide(t))).ToList();
        return calls.Count > 0 && calls.All(call => call.GroupNum == group.GroupNum &&
            dynDeal.DynamicGroups.All(g => deal.DealTriggers.Any(t =>
                t.GroupNum == g.GroupNum && t.TriggerType == call.TriggerType && t.IsMandatory == call.IsMandatory)));
    }

    /// <summary>
    ///     Re-times collateral periods that fall BEFORE the first pay date onto
    ///     the deal's pay schedule, one collateral month per distribution.
    ///
    ///     The pool is projected monthly starting at whatever date it is handed
    ///     (for pricing at/near closing this is the closing/cutoff date, which is
    ///     before — and often on a different day-of-month than — the first pay
    ///     date). The amortizer emits a FULL month of interest for every period,
    ///     so a pool projected one month ahead of the first pay date produces an
    ///     extra full "stub" month. The first-pay fold in <see cref="Waterfall" />
    ///     then adds that stub month INTO the first paying period, and because the
    ///     ResidualInterest (XS) class sweeps whatever interest is left after the
    ///     coupon classes, it collects ~2 months of collateral interest in the
    ///     first period — paying out more than the pool earned (graam-harmony
    ///     #2748).
    ///
    ///     Mapping the i-th monthly collateral period to the i-th pay date makes
    ///     the earliest (stub) period fund the first distribution and shifts the
    ///     rest forward one slot each — one month per distribution, nothing
    ///     double-counted and nothing dropped. This is a no-op for a pool that
    ///     already starts on the first pay date (the common case: all WAL and
    ///     scenario-screen deals), and only applies to monthly-pay deals since the
    ///     amortizer emits monthly collateral.
    /// </summary>
    private static IList<PeriodCashflows> AlignStubPeriodsToPaySchedule(
        IDeal deal, GroupStarts? groupStarts, IList<PeriodCashflows> periodCashflows)
    {
        // Re-timing is itself a policy, and it PRE-EMPTS the fold: once every period has
        // been moved onto the pay schedule nothing is left before the boundary, so Fold and
        // Drop become indistinguishable. A caller asking for either is asking for the
        // collateral NOT to be re-dated.
        if (deal.FirstPeriodCollateralPolicyEnum != FirstPeriodCollateralPolicyEnum.Align)
            return periodCashflows;

        if (groupStarts != null)
            return groupStarts.Align(periodCashflows);

        var firstTranche = deal.Tranches.FirstOrDefault();
        if (firstTranche == null || firstTranche.PayFrequency != 12 || periodCashflows.Count == 0)
            return periodCashflows;

        var firstPayActual = firstTranche.FirstPayDate;
        var firstPayMonth = new DateTime(firstPayActual.Year, firstPayActual.Month, 1);

        var result = new List<PeriodCashflows>(periodCashflows.Count);
        var changed = false;

        foreach (var group in periodCashflows.GroupBy(p => p.GroupNum))
        {
            var ordered = group.OrderBy(p => p.CashflowDate).ToList();

            // No stub — pool already starts on/after the first pay date. Leave
            // this group's dates untouched.
            if (ordered[0].CashflowDate >= firstPayMonth)
            {
                result.AddRange(ordered);
                continue;
            }

            for (var i = 0; i < ordered.Count; i++)
            {
                var cf = ordered[i].Clone();
                cf.CashflowDate = firstPayActual.AddMonths(i);
                result.Add(cf);
            }

            changed = true;
        }

        return changed ? result : periodCashflows;
    }

    /// <summary>
    ///     Months between distributions, from the tranches' <c>PayFrequency</c>. One calendar per
    ///     deal: tranches that disagree are refused rather than resolved to one of them, since the
    ///     waterfall distributes every class on the same dates.
    /// </summary>
    private static int DistributionMonths(IDeal deal)
    {
        // Expense rows are bookkeeping tranches: they are paid at the EXPENSE step of whatever
        // period runs, so they follow the deal's calendar rather than state one. The readers copy
        // a note's calendar onto them (ExpenseCalendar) only so their rows carry the notes' dates;
        // a caller-built deal may still give them any frequency, so they are never counted here.
        var distinct = deal.Tranches
            .Where(t => t.CashflowTypeEnum != CashflowType.Expense)
            .Select(t => PayCalendar.MonthsPerPeriod(t.PayFrequency))
            .Distinct()
            .ToList();
        if (distinct.Count > 1)
            throw new DealModelingException(deal.DealName,
                "Tranches state different payment frequencies ("
                + string.Join(", ", deal.Tranches
                    .Where(t => t.CashflowTypeEnum != CashflowType.Expense)
                    .Select(t => $"{t.TrancheName}={t.PayFrequency}"))
                + "); the waterfall distributes every class on one calendar.");
        return distinct.FirstOrDefault(1);
    }

    /// <summary>
    ///     Gets the default execution order when none is specified. RESERVE_DEPOSIT runs only for
    ///     a deal that declared the step: a reserve-typed tranche with no deposit step is not a
    ///     waterfall this order should start moving cash through.
    /// </summary>
    private static List<string> GetDefaultExecutionOrder(IDeal deal)
    {
        var order = new List<string>
        {
            "EXPENSE",
            "INTEREST",
            "PRINCIPAL_SCHEDULED",
            "PRINCIPAL_UNSCHEDULED",
            "PRINCIPAL_RECOVERY"
        };
        if (CarriesAccrualClasses(deal))
            order.Add("ACCRUAL");
        order.Add("WRITEDOWN");
        if (deal.DeclaresReserveDeposit)
            order.Add("RESERVE_DEPOSIT");
        order.Add("EXCESS_TURBO");
        order.Add("EXCESS_RELEASE");
        return order;
    }

    /// <summary>A class of the deal pays from Accrual: an accrual (Z) class.</summary>
    private static bool CarriesAccrualClasses(IDeal deal) =>
        deal.DealStructures.Any(ds =>
            string.Equals(ds.PayFrom, nameof(PayFromEnum.Accrual), StringComparison.OrdinalIgnoreCase) ||
            (ds.PayFrom ?? "").StartsWith("z", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    ///     An accrual (Z) class is paid right only when three things hold, and each one missing
    ///     still runs and returns a plausible grid, so each is refused:
    ///     <list type="bullet">
    ///         <item>the order runs ACCRUAL — without it the Z is paid its coupon in cash, as a
    ///         current-pay class, and the classes its accrual is directed to get none of it;</item>
    ///         <item>the Z is in the INTEREST structure — its coupon accrues there, and ACCRUAL
    ///         turns that coupon into balance, so a Z outside INTEREST would be paid principal
    ///         out of interest it was never credited with;</item>
    ///         <item>its Accrual Amount has somewhere stated to go (SET_SPEC_ACC_STRUCT, or a
    ///         group-wide SET_ACC_STRUCT) — the fallback to the scheduled-principal structure is a
    ///         guess at the document's order.</item>
    ///     </list>
    ///     ACCRUAL on a deal with no accrual class is refused too: the order says the deal has one.
    /// </summary>
    private static void ValidateAccrualClasses(IDeal deal, DynamicGroup dynGroup, List<string> executionOrder)
    {
        var accrualClasses = dynGroup.DynamicClasses
            .Where(dc => !dc.Tranche.IsPseudo && dc.DealStructure != null &&
                         dc.DealStructure.PayFromEnum == PayFromEnum.Accrual)
            .ToList();
        var runsAccrual = executionOrder.Any(s => string.Equals(s, "ACCRUAL", StringComparison.OrdinalIgnoreCase));

        if (accrualClasses.Count == 0)
        {
            if (runsAccrual && !CarriesAccrualClasses(deal))
                throw new DealModelingException(deal.DealName,
                    "The execution order runs ACCRUAL, but no class of the deal accrues. Name each " +
                    "accrual (Z) class in an ACCRUAL step, or take ACCRUAL out of the order.");
            return;
        }

        var names = string.Join(", ", accrualClasses.Select(dc => dc.Tranche.TrancheName));
        if (!runsAccrual)
            throw new DealModelingException(deal.DealName,
                $"{names} accrue{(accrualClasses.Count == 1 ? "s" : "")}, but the execution order " +
                "has no ACCRUAL step, so each would be paid its coupon in cash and the classes its " +
                "Accrual Amount is directed to would get none of it. Add ACCRUAL after the PRINCIPAL steps.");

        var interestLeaves = OrderedLeaves(dynGroup.InterestPayable).OfType<DynamicClass>().ToHashSet();
        var outside = accrualClasses.Where(dc => !interestLeaves.Contains(dc)).ToList();
        if (outside.Count > 0)
            throw new DealModelingException(deal.DealName,
                $"{string.Join(", ", outside.Select(dc => dc.Tranche.TrancheName))} accrue" +
                $"{(outside.Count == 1 ? "s" : "")} but {(outside.Count == 1 ? "is" : "are")} not in the " +
                "INTEREST structure. An accrual class's coupon accrues in INTEREST, and ACCRUAL adds it to " +
                "the balance; outside INTEREST it would be paid principal out of interest it was never " +
                "credited with. Add it to the INTEREST step.");

        var undirected = accrualClasses
            .Where(dc => dynGroup.GetAccrualPayable(dc.Tranche.TrancheName) == null && dynGroup.AccrualPayable == null)
            .ToList();
        if (undirected.Count > 0)
            throw new DealModelingException(deal.DealName,
                $"No structure is stated for the Accrual Amount of " +
                $"{string.Join(", ", undirected.Select(dc => dc.Tranche.TrancheName))}. State it on the " +
                "ACCRUAL step (or SET_SPEC_ACC_STRUCT) in the document's order.");
    }

    /// <summary>
    ///     A note paid outside the overcollateralization is paid by EXCESS_TURBO alone, against an OC
    ///     target. Without one, or named in a step that pays the notes, it would be paid nothing or
    ///     paid twice, so the deal is refused.
    /// </summary>
    private static void ValidateOutsideOvercollateralization(IDeal deal, DynamicGroup dynGroup,
        List<string> executionOrder)
    {
        var outside = dynGroup.OutsideOvercollateralizationClasses;
        if (outside.Count == 0)
            return;
        var names = string.Join(", ", outside.Select(dc => dc.Tranche.TrancheName));
        if (deal.OcTargetConfig == null || deal.ExcessTurboToPool ||
            !executionOrder.Any(s => string.Equals(s, "EXCESS_TURBO", StringComparison.OrdinalIgnoreCase)))
            throw new DealModelingException(deal.DealName,
                $"{names} {(outside.Count == 1 ? "is" : "are")} paid outside the overcollateralization, " +
                "out of what is left after the notes reach their OC target, and the deal has no EXCESS_TURBO " +
                "step with an OC target to pay them. Add one, or take outsideOvercollateralization off.");
        var paying = new[] { dynGroup.InterestPayable, dynGroup.ScheduledPayable, dynGroup.TurboPayable }
            .Where(p => p != null)
            .SelectMany(p => OrderedLeaves(p!).OfType<DynamicClass>())
            .ToHashSet();
        var named = outside.Where(paying.Contains).Select(dc => dc.Tranche.TrancheName).ToList();
        if (named.Count > 0)
            throw new DealModelingException(deal.DealName,
                $"{string.Join(", ", named)} {(named.Count == 1 ? "is" : "are")} paid outside the " +
                "overcollateralization, and EXCESS_TURBO pays its interest and principal, but a step that " +
                "pays the notes names it too, so it would be paid twice. Take it out of the INTEREST, " +
                "PRINCIPAL and EXCESS_TURBO structures.");
    }

    /// <summary>
    ///     Validates that all required payable structures are set.
    /// </summary>
    private void ValidateRequiredPayables(IDeal deal, DynamicGroup dynGroup, List<string> executionOrder)
    {
        ValidateAccrualClasses(deal, dynGroup, executionOrder);
        ValidateOutsideOvercollateralization(deal, dynGroup, executionOrder);

        if (dynGroup.InterestPayable == null)
            throw new DealModelingException(deal.DealName,
                "ComposableStructure requires INTEREST step in waterfall. Add SET_INTEREST_STRUCT rule.");

        if (dynGroup.ScheduledPayable == null)
            throw new DealModelingException(deal.DealName,
                "ComposableStructure requires PRINCIPAL (scheduled) step in waterfall. Add SET_SCHED_STRUCT rule.");

        if (dynGroup.WritedownPayable == null)
            throw new DealModelingException(deal.DealName,
                "ComposableStructure requires WRITEDOWN step in waterfall. Add SET_WRITEDOWN_STRUCT rule.");

        // A Modification Loss Priority is only reachable through its own step, and the step only
        // does anything with a ladder. Either half alone is a SILENT no-model: the amount is
        // posted, nothing books it, and the run comes back a plausible number short. Both
        // directions fail loudly instead — this axis moves credit enhancement, so a run that
        // quietly skipped it is worse than one that did not start.
        var hasModificationStep = executionOrder.Any(s =>
            string.Equals(s, "MODIFICATION_LOSS", StringComparison.OrdinalIgnoreCase));

        if (hasModificationStep && (dynGroup.ModificationLossLadder?.Rungs.Count ?? 0) == 0)
            // Rungs, not just a ladder object: SET_MODLOSS_WRITEUP mints a rung-less ladder on
            // its own, so a rule set with the write-up verb and a missing or misspelled
            // SET_MODLOSS_STRUCT used to validate clean, take the posted amount, allocate none
            // of it and return a plausible grid.
            throw new DealModelingException(deal.DealName,
                "The waterfall has a MODIFICATION_LOSS step but no Modification Loss Priority was " +
                "set for this class group. Add a SET_MODLOSS_STRUCT rule (or 'rungs' on the step).");

        if (!hasModificationStep && dynGroup.ModificationLossLadder != null)
            throw new DealModelingException(deal.DealName,
                "A Modification Loss Priority is defined but the execution order has no " +
                "MODIFICATION_LOSS step, so no Modification Loss Amount would ever be allocated. " +
                "Add MODIFICATION_LOSS to executionOrder, ahead of INTEREST.");

        // POSITION, not just presence. The error above states the requirement; nothing checked
        // it, and the ladder is wrong in both directions if the step is misplaced:
        //
        //   after INTEREST  — every interest priority is a no-op on cash. PayInterest has
        //                     already read the coupon with ModificationLoss still zero and paid
        //                     it, so the rung consumes the amount and reduces nothing. On an
        //                     agency-CRT ladder that is most of the allocation.
        //   after WRITEDOWN — the step reserves notional capacity for a write-down that has
        //                     ALREADY been applied, so every notional rung is docked twice and
        //                     the amount cascades to classes senior to where the document puts it.
        //
        // The ladder, the amount and the order all arrive from the caller, so this is the
        // likeliest way a correct engine still produces a wrong number.
        if (hasModificationStep)
        {
            var modIndex = executionOrder.FindIndex(s =>
                string.Equals(s, "MODIFICATION_LOSS", StringComparison.OrdinalIgnoreCase));
            var interestIndex = executionOrder.FindIndex(s =>
                string.Equals(s, "INTEREST", StringComparison.OrdinalIgnoreCase));
            var writedownIndex = executionOrder.FindIndex(s =>
                string.Equals(s, "WRITEDOWN", StringComparison.OrdinalIgnoreCase));

            if (interestIndex >= 0 && modIndex > interestIndex)
                throw new DealModelingException(deal.DealName,
                    "MODIFICATION_LOSS runs after INTEREST in the execution order. Its interest " +
                    "priorities reduce the SAME Payment Date's Interest Payment Amount, which has " +
                    "already been paid by then, so they would consume the Modification Loss " +
                    "Amount and reduce nothing. Move MODIFICATION_LOSS ahead of INTEREST.");

            if (writedownIndex >= 0 && modIndex > writedownIndex)
                throw new DealModelingException(deal.DealName,
                    "MODIFICATION_LOSS runs after WRITEDOWN in the execution order. It reserves " +
                    "each notional priority's capacity for the period's Preliminary Tranche " +
                    "Write-down Amount, which would already have been applied, so every priority " +
                    "would be docked twice. Move MODIFICATION_LOSS ahead of WRITEDOWN.");
        }

        ValidateLossSteps(deal, dynGroup, executionOrder);
        ValidatePrepaymentPenaltyStep(deal, dynGroup, executionOrder);

        // The coverage cascade IS a per-level interleaving of interest and principal
        // (each failing level diverts interest to principal mid-interest-waterfall),
        // so combining it with the interleaved waterfall orders would run two
        // conflicting notions of "per level". Fail loudly instead of silently
        // producing one of them.
        if (deal.CoverageCascade is { Count: > 0 } && deal.WaterfallOrder != WfOrder.Standard)
            throw new DealModelingException(deal.DealName,
                "CoverageCascade requires the standard waterfall order; interleaved " +
                "(interestFirst/principalFirst) INTEREST/PRINCIPAL is not supported with per-level coverage tests.");

        // At most one ExcessInterest (XS / monthly-excess-cashflow) tranche per interest
        // group. The interest sweep (DynamicClass.PayInterest) gives the first
        // such tranche `availableFunds - interestPaid` — i.e. ALL remaining
        // interest — so a second residual in the same group is silently zeroed
        // (first-wins). Cash still conserves and nothing throws, so the error is
        // invisible at runtime; fail loudly at deal build instead. Mirrors the
        // SingleOrDefault contract the legacy TrancheAllocator relied on (which
        // threw on duplicates). Scoped per group, so a multi-group deal may
        // legitimately carry one residual each.
        var residualTranches = dynGroup.DynamicClasses
            .SelectMany(dc => dc.DynamicTranches)
            .Where(dt => dt.Tranche.CouponTypeEnum == CouponType.ExcessInterest)
            .ToList();
        if (residualTranches.Count > 1)
            throw new DealModelingException(deal.DealName,
                $"Interest group has {residualTranches.Count} ExcessInterest (excess-spread) tranches " +
                $"({string.Join(", ", residualTranches.Select(dt => dt.Tranche.TrancheName))}); at most one is " +
                "supported — the interest sweep pays all residual to the first, silently zeroing the rest.");

        // An Exchanged (combinable / MACR) class pays through the component notes
        // it combines, via a PayFrom=Exchange structure whose ExchangableTranche
        // names those components. A class typed Exchanged but missing that
        // reference — e.g. a plain debt note mis-typed as Exchanged by an
        // upstream extractor — would otherwise NRE deep in the subordination walk
        // (DynamicGroup.SubordinateClasses splits a null ExchangableTranche). Fail
        // loudly and actionably here instead (cf. #42).
        foreach (var dc in dynGroup.DynamicClasses)
        {
            var ds = dc.DealStructure;
            if (ds is not { PayFromEnum: PayFromEnum.Exchange })
                continue;

            if (string.IsNullOrWhiteSpace(ds.ExchangableTranche))
                throw new DealModelingException(deal.DealName,
                    $"Class '{dc.Tranche.TrancheName}' is typed Exchanged but names no component classes " +
                    "(exchangableTranche is empty). An Exchanged/combinable class must reference the classes " +
                    "it combines; a plain debt note should be typed Offered (or similar), not Exchanged.");

            // A component may be another group's class: an exchange class is settled from its
            // components wherever they are (BaseStructure.PayExchangeables).
            foreach (var component in ds.ExchangableTranche.Split(
                         ',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                if (dynGroup.ClassByName(component) == null &&
                    !deal.DealStructures.Any(other => other.ClassGroupName == component))
                    throw new DealModelingException(deal.DealName,
                        $"Class '{dc.Tranche.TrancheName}' (Exchanged) references unknown component class " +
                        $"'{component}'.");
        }
    }

    /// <summary>What a step of the execution order does to the notes.</summary>
    private enum StepEffect
    {
        /// <summary>Pays the notes out of the period's collections: their coupons, their principal.</summary>
        PaysNotesFromCollections,

        /// <summary>Pays the notes principal out of the interest the collections steps left.</summary>
        PaysNotesFromExcess,

        /// <summary>Writes the notes down.</summary>
        WritesNotesDown,

        /// <summary>
        ///     Writes the notes written down earlier back up to the pool. It needs an overPool
        ///     WRITEDOWN ahead of it, which already closes the order to steps that pay the notes.
        /// </summary>
        WritesNotesUp,

        /// <summary>Pays out all the interest left.</summary>
        PaysOutInterestLeft,

        /// <summary>
        ///     Never pays the notes principal: it takes what it is owed out of the interest left and
        ///     leaves the rest for the next step.
        /// </summary>
        NeverPaysNotesPrincipal
    }

    /// <summary>
    ///     Every name the step switch answers to, with what the step does to the notes. The switch
    ///     runs no name that is not listed here, so a step added to it has to state its effect
    ///     before it can run, and the position rule in <see cref="ValidateLossSteps" /> reads the
    ///     effect, not the name.
    /// </summary>
    /// <summary>
    ///     A PREPAYMENT_PENALTY step and the allocation it pays by (SET_PENALTY_STRUCT, or 'shares'
    ///     on the step) come together, and the step runs after INTEREST. Either half alone pays the
    ///     penalties to no class; and INTEREST sets each class's interest for the period, so a
    ///     penalty paid ahead of it would be overwritten. On a deal whose waterfall states its
    ///     collateral groups (<see cref="IDeal.StatedGroups" />) the order is the deal's and a group
    ///     whose collateral charges no penalty states no step: a penalty its collateral does collect
    ///     with no allocation is refused in the period it is collected.
    /// </summary>
    private static void ValidatePrepaymentPenaltyStep(IDeal deal, DynamicGroup dynGroup, List<string> executionOrder)
    {
        var penaltyIndex = executionOrder.FindIndex(s =>
            string.Equals(s, "PREPAYMENT_PENALTY", StringComparison.OrdinalIgnoreCase));
        var grouped = deal.StatedGroups is { Count: > 0 };
        if (penaltyIndex >= 0 && dynGroup.PrepaymentPenaltyAllocation == null && !grouped)
            throw new DealModelingException(deal.DealName,
                "The waterfall has a PREPAYMENT_PENALTY step but no class to pay the penalties to " +
                "for this class group. State the step's 'shares' (or a SET_PENALTY_STRUCT rule).");
        if (penaltyIndex < 0 && dynGroup.PrepaymentPenaltyAllocation != null)
            throw new DealModelingException(deal.DealName,
                "The deal states where prepayment penalties are paid but the execution order has no " +
                "PREPAYMENT_PENALTY step. Add it to executionOrder, after INTEREST.");
        if (penaltyIndex < 0)
            return;
        var interestIndex = executionOrder.FindIndex(s =>
            string.Equals(s, "INTEREST", StringComparison.OrdinalIgnoreCase));
        if (interestIndex < 0 || penaltyIndex < interestIndex)
            throw new DealModelingException(deal.DealName,
                "PREPAYMENT_PENALTY runs before INTEREST in the execution order. INTEREST sets each " +
                "class's interest for the period, so a penalty paid ahead of it is overwritten. Move " +
                "PREPAYMENT_PENALTY after INTEREST.");
    }

    /// <summary>
    ///     Pays the period's prepayment penalties (<see cref="PeriodCashflows.PrepaymentPenalty" />) to
    ///     the classes the deal names, each its share, as interest: added to the tranche's
    ///     <see cref="TrancheCashflow.Interest" /> and reported in its
    ///     <see cref="TrancheCashflow.PrepaymentPenalty" />. Whole, not through
    ///     <see cref="IPayable.PayInterest" />: that pays a class up to the interest it is due, and a
    ///     penalty is due to none (<see cref="PrepaymentPenaltyAllocation" />).
    /// </summary>
    private void PayPrepaymentPenaltyStep(DynamicGroup dynGroup, PeriodCashflows periodCf)
    {
        var penalty = periodCf.PrepaymentPenalty;
        if (penalty == 0 || dynGroup.PrepaymentPenaltyAllocation is not { } allocation)
            return;
        if (allocation.BySubgroup is not { } bySubgroup)
        {
            PayPenalty(allocation, penalty, periodCf.CashflowDate);
            return;
        }

        var deal = dynGroup.Deal.DealName;
        var unknown = bySubgroup.Keys.FirstOrDefault(s => periodCf.StatedSubgroups?.Contains(s) != true);
        if (unknown != null)
            throw new DealModelingException(deal,
                $"A prepayment penalty share is of subgroup {unknown}'s penalties, and group {dynGroup.GroupNum}'s " +
                "collateral states no such subgroup.");
        var paid = 0.0;
        foreach (var (subgroup, part) in bySubgroup)
        {
            var collected = periodCf.Subgroups?.GetValueOrDefault(subgroup)?.PrepaymentPenalty ?? 0.0;
            if (collected == 0)
                continue;
            PayPenalty(part, collected, periodCf.CashflowDate);
            paid += collected;
        }

        if (Math.Abs(penalty - paid) > 0.005)
            throw new DealModelingException(deal,
                $"Group {dynGroup.GroupNum}'s collateral collects {penalty:N2} of prepayment penalties on " +
                $"{periodCf.CashflowDate:yyyy-MM-dd} and the subgroups the shares name collect {paid:N2} of them. State " +
                "the shares of every subgroup whose collateral pays penalties.");
    }

    /// <summary>Pays <paramref name="penalty" /> dollars of penalties by one allocation's shares.</summary>
    private void PayPenalty(PrepaymentPenaltyAllocation allocation, double penalty, DateTime cashflowDate)
    {
        foreach (var (target, pct) in allocation.Split(cashflowDate, _penaltyOpening))
        {
            var amount = penalty * pct / 100.0;
            var cf = target.DynamicTranches[0].GetCashflow(cashflowDate);
            cf.Interest += amount;
            cf.PrepaymentPenalty += amount;
        }
    }

    /// <summary>The balances the period opened with that a penalty share reads, or null when none does.</summary>
    private IReadOnlyDictionary<DynamicClass, double>? _penaltyOpening;

    /// <summary>
    ///     Pays the penalties whose shares read balances after the date's payments, wherever the step
    ///     sits in the order. Called after the last step and any redemption, which are payments too.
    /// </summary>
    private void PayPenaltiesAfterPayments(DynamicGroup dynGroup, PeriodCashflows periodCf)
    {
        if (dynGroup.PrepaymentPenaltyAllocation is not { PaidAfterPayments: true })
            return;
        var before = _cashLedger != null ? CashRecorded(dynGroup, periodCf.CashflowDate) : 0.0;
        PayPrepaymentPenaltyStep(dynGroup, periodCf);
        _cashLedger?.Collect(periodCf.PrepaymentPenalty);
        _cashLedger?.Record("PREPAYMENT_PENALTY", periodCf.CashflowDate, periodCf.PrepaymentPenalty,
            CashRecorded(dynGroup, periodCf.CashflowDate) - before);
    }

    private static readonly IReadOnlyDictionary<string, StepEffect> StepEffects =
        new Dictionary<string, StepEffect>(StringComparer.OrdinalIgnoreCase)
        {
            // INTEREST pays principal too: a coverage cascade's diversion.
            ["INTEREST"] = StepEffect.PaysNotesFromCollections,
            ["PRINCIPAL_SCHEDULED"] = StepEffect.PaysNotesFromCollections,
            ["PRINCIPAL_UNSCHEDULED"] = StepEffect.PaysNotesFromCollections,
            ["PRINCIPAL_RECOVERY"] = StepEffect.PaysNotesFromCollections,
            ["SUPPLEMENTAL_REDUCTION"] = StepEffect.PaysNotesFromCollections,
            // Pays the accrual (Z) classes' coupon, which INTEREST accrued on them, as principal
            // to the classes each Z's Accrual Amount is directed to.
            ["ACCRUAL"] = StepEffect.PaysNotesFromCollections,
            ["MODIFICATION_LOSS"] = StepEffect.PaysNotesFromCollections,
            // Pays the classes the penalties the collateral collected, as interest: cash of its
            // own, outside the running totals, and never principal.
            ["PREPAYMENT_PENALTY"] = StepEffect.NeverPaysNotesPrincipal,
            ["EXCESS_TURBO"] = StepEffect.PaysNotesFromExcess,
            ["WRITEDOWN"] = StepEffect.WritesNotesDown,
            ["WRITEUP"] = StepEffect.WritesNotesUp,
            ["EXCESS"] = StepEffect.PaysOutInterestLeft,
            ["EXCESS_RELEASE"] = StepEffect.PaysOutInterestLeft,
            ["EXPENSE"] = StepEffect.NeverPaysNotesPrincipal,
            ["RESERVE_DEPOSIT"] = StepEffect.NeverPaysNotesPrincipal,
            // Pays the notes carried-over interest, never principal.
            ["CAP_CARRYOVER"] = StepEffect.NeverPaysNotesPrincipal
        };

    /// <summary>
    ///     The two step fields that say how excess spread meets losses (WRITEDOWN's size and
    ///     EXCESS_TURBO's zero target) are only right in some execution orders. A wrong order
    ///     still runs and returns a plausible grid with principal or a loss counted wrongly, so it
    ///     is refused. A deal that states neither field is not checked.
    ///     <para>
    ///         An order can be wrong three ways, and the rule has a part for each, all read off
    ///         <see cref="StepEffects" />. Presence: the steps that pay the notes what the
    ///         collections owe them are all there (<see cref="ValidateStepCounts" />). Count: no
    ///         step that pays the notes, writes them down or pays out the interest left is named
    ///         twice. Position: the steps that pay the notes from collections run first, then
    ///         EXCESS_TURBO, and no step that pays the notes runs after an overPool WRITEDOWN or
    ///         after the step that pays out the interest left. Steps that never pay the notes
    ///         principal sit anywhere, any number of times.
    ///     </para>
    ///     <para>
    ///         The rule lists what is wrong with an order, and an order is not all a deal is. So
    ///         two more things stand beside it. The fields are accepted only on a deal of the
    ///         shape they have been tested on (<see cref="ValidateLossStepShape" />,
    ///         <see cref="ValidateLossStepCollateral" />); any other is refused as not supported
    ///         with these fields. And the two steps that measure the notes against the pool check
    ///         what they find as they run (<see cref="RefuseUnpaidPrincipal" />,
    ///         <see cref="PayExcessTurboToPool" />), whatever the order or the structures are.
    ///     </para>
    /// </summary>
    private static void ValidateLossSteps(IDeal deal, DynamicGroup dynGroup, List<string> executionOrder)
    {
        var overPool = deal.WritedownSize == WritedownSize.OverPool;
        if (!deal.WritesUp && executionOrder.Any(s => s.Equals("WRITEUP", StringComparison.OrdinalIgnoreCase)))
            throw new DealModelingException(deal.DealName,
                "The execution order names WRITEUP but the deal does not state it, so it was never checked. " +
                "Build the deal through the loss-step mapper, which reads WRITEUP off the steps and the order.");
        if (deal.WritesUp)
            ValidateWriteUp(deal, dynGroup, executionOrder);
        if (!overPool && !deal.ExcessTurboToPool)
            return;

        ValidateLossStepShape(deal, dynGroup);

        if (overPool && executionOrder.Any(s => s.Equals("MODIFICATION_LOSS", StringComparison.OrdinalIgnoreCase)))
            throw new DealModelingException(deal.DealName,
                "WRITEDOWN is sized overPool on a deal with a MODIFICATION_LOSS step. That step runs " +
                "ahead of INTEREST and reserves each class's capacity for the period's write-down, " +
                "which overPool does not know until the notes have been paid. Size the write-down " +
                "periodLoss.");

        if (deal.ExcessTurboToPool)
            ValidateTurboToPool(deal, dynGroup, executionOrder);

        // A name the table does not list is refused by the step switch, which says so.
        var running = executionOrder.Where(StepEffects.ContainsKey).ToList();
        ValidateStepCounts(deal, running, overPool);

        // The step after which collections can no longer pay the notes, and the step after which
        // nothing can. Null until the order reaches one.
        string? closedToCollections = null, closedToTheNotes = null;
        foreach (var step in running)
        {
            var effect = StepEffects[step];

            var blocker = effect switch
            {
                StepEffect.PaysNotesFromCollections => closedToCollections,
                StepEffect.PaysNotesFromExcess => closedToTheNotes,
                _ => null
            };
            if (blocker != null)
                throw new DealModelingException(deal.DealName, OutOfPlace(deal, step, blocker));

            switch (effect)
            {
                case StepEffect.PaysNotesFromExcess:
                    closedToCollections ??= step;
                    break;
                case StepEffect.WritesNotesDown when overPool:
                case StepEffect.PaysOutInterestLeft:
                    closedToCollections ??= step;
                    closedToTheNotes ??= step;
                    break;
            }
        }
    }

    private static readonly string[] PrincipalBySource =
    {
        "PRINCIPAL_SCHEDULED", "PRINCIPAL_UNSCHEDULED", "PRINCIPAL_RECOVERY"
    };

    /// <summary>
    ///     Presence and count. The notes are measured against the pool once collections have paid
    ///     them, so a collections step the order leaves out has its principal or its coupons
    ///     counted as a loss or as excess. A step named twice is a mis-stated order: INTEREST
    ///     named again pays the coupons again.
    /// </summary>
    private static void ValidateStepCounts(IDeal deal, List<string> running, bool overPool)
    {
        // EXCESS is EXCESS_RELEASE under its other name.
        static string Name(string step)
        {
            var name = step.ToUpperInvariant();
            return name == "EXCESS" ? "EXCESS_RELEASE" : name;
        }

        var names = running.Select(Name).ToList();

        var required = new List<string> { "INTEREST" };
        required.AddRange(PrincipalBySource);
        if (overPool)
            required.Add("WRITEDOWN");

        foreach (var name in required.Where(name => !names.Contains(name)))
            throw new DealModelingException(deal.DealName,
                $"The execution order has no {name} step. " + name switch
                {
                    "INTEREST" =>
                        "The notes' coupons would never be paid, and the interest that owes them would " +
                        "be counted as excess. Add INTEREST ahead of the steps that pay out of excess.",
                    "WRITEDOWN" =>
                        "The write-down is sized overPool and the order never runs it, so nothing would " +
                        "ever be written down. Add WRITEDOWN after the steps that pay the notes.",
                    _ =>
                        "That principal would never reach the notes, so they would stand above the pool " +
                        "by it and it would be paid out of excess or written down as a loss. Add " +
                        $"{name} ahead of the steps that pay out of excess or write down."
                });

        var twice = names.FirstOrDefault(name =>
            StepEffects[name] != StepEffect.NeverPaysNotesPrincipal && names.Count(n => n == name) > 1);
        if (twice != null)
            throw new DealModelingException(deal.DealName,
                $"{twice} is named {names.Count(n => n == twice)} times in the execution order" +
                (twice == "EXCESS_RELEASE" ? " (EXCESS is the same step)" : "") +
                ". A deal that sizes its write-down overPool or states a turbo target of zero names " +
                "each step that pays the notes, writes them down or pays out the interest left once. " +
                "Name it once.");
    }

    /// <summary>Why <paramref name="step" /> cannot run after <paramref name="blocker" />.</summary>
    private static string OutOfPlace(IDeal deal, string step, string blocker)
    {
        var late = step.ToUpperInvariant();
        var ahead = blocker.ToUpperInvariant();
        var why = StepEffects[blocker] switch
        {
            StepEffect.PaysNotesFromExcess =>
                $"{ahead} pays the notes principal out of the interest the steps ahead of it left, so every " +
                "step that pays the notes from the period's collections runs ahead of it: run after it, " +
                $"{late} has its payment counted as excess, or finds the interest already spent. " +
                $"Move {late} ahead of {ahead}.",
            StepEffect.WritesNotesDown =>
                "WRITEDOWN is sized overPool, which writes down what the notes stand above the pool by " +
                $"after they have been paid, and {late} can still pay them. Move it ahead of WRITEDOWN, " +
                "or size the write-down periodLoss.",
            _ =>
                $"{ahead} pays out all the interest left, so a step that pays the notes cannot follow it. " +
                $"Move {late} ahead of {ahead}."
        };
        return $"{late} runs after {ahead} in the execution order. {why}" +
               (deal.ExecutionOrder is { Count: > 0 }
                   ? ""
                   : " The deal states no executionOrder, so this is the default order: state one.");
    }

    private static bool StatesALossField(IDeal deal) =>
        deal.WritedownSize == WritedownSize.OverPool || deal.ExcessTurboToPool;

    private static string NotSupportedWithLossFields(IDeal deal) =>
        (deal.WritedownSize == WritedownSize.OverPool && deal.ExcessTurboToPool
            ? "A write-down sized overPool and a turbo target of zero are"
            : deal.ExcessTurboToPool
                ? "A turbo target of zero is"
                : "A write-down sized overPool is") +
        " not supported on a deal with ";

    /// <summary>
    ///     The collateral a deal that states either field may run on: one group, with no
    ///     forbearance. Both steps measure the group's funded classes against its pool balance.
    ///     Classes shared by two groups would be measured against one group's pool, and a
    ///     forbearance balance is in the notes and not in that pool balance, so either would be
    ///     written down as a loss.
    /// </summary>
    /// <summary>
    ///     A unified waterfall that states its collateral groups (<see cref="IDeal.StatedGroups" />)
    ///     runs on collateral carrying exactly those groups. A stated group with no collateral rows
    ///     never opens, so its classes would be paid nothing; collateral in a group no step states
    ///     has no classes, so it would never be distributed. Either is refused, naming the groups.
    /// </summary>
    private static void ValidateStatedGroupCollateral(IDeal deal, IEnumerable<PeriodCashflows> periodCashflows)
    {
        if (deal.StatedGroups == null || deal.StatedGroups.Count == 0)
            return;
        var stated = deal.StatedGroups.ToHashSet(StringComparer.Ordinal);
        var carried = periodCashflows.Select(p => p.GroupNum).ToHashSet(StringComparer.Ordinal);
        var missing = stated.Except(carried).OrderBy(g => g, StringComparer.Ordinal).ToList();
        var extra = carried.Except(stated).OrderBy(g => g, StringComparer.Ordinal).ToList();
        if (missing.Count == 0 && extra.Count == 0)
            return;
        var why = new List<string>();
        if (missing.Count > 0)
            why.Add($"group(s) {string.Join(", ", missing)} have steps and no collateral, so their classes " +
                    "would be paid nothing");
        if (extra.Count > 0)
            why.Add($"group(s) {string.Join(", ", extra)} have collateral and no steps, so it would never be " +
                    "distributed");
        throw new DealModelingException(deal.DealName,
            "The waterfall's collateral groups and the collateral's do not match: " + string.Join("; ", why) + ".");
    }

    /// <summary>
    ///     Post the interest of each group that pools it (<see cref="IDeal.PooledInterestGroups" />)
    ///     in group 1's row of the same period, so group 1's INTEREST step pays it: a CMBS asset
    ///     group's loan, whose interest is the pool's. Interest and net interest move; principal,
    ///     balances and every other field stay in the group's row. A period with no group-1 row
    ///     keeps its rows as they are.
    /// </summary>
    private static void PoolGroupInterest(IDeal deal, IEnumerable<PeriodCashflows> periodCashflows)
    {
        if (deal.PooledInterestGroups == null || deal.PooledInterestGroups.Count == 0)
            return;
        var pooled = deal.PooledInterestGroups.ToHashSet(StringComparer.Ordinal);
        foreach (var period in periodCashflows.GroupBy(pc => pc.CashflowDate))
        {
            var main = period.FirstOrDefault(pc => pc.GroupNum == "1");
            if (main == null)
                continue;
            foreach (var row in period.Where(pc => pooled.Contains(pc.GroupNum)))
            {
                main.Interest += row.Interest;
                main.NetInterest += row.NetInterest;
                row.Interest = 0;
                row.NetInterest = 0;
            }
        }
    }

    private static void ValidateLossStepCollateral(IDeal deal, IEnumerable<PeriodCashflows> periodCashflows)
    {
        if (!StatesALossField(deal))
            return;

        var periods = periodCashflows.ToList();
        var groups = periods.Select(p => p.GroupNum).Distinct().OrderBy(g => g, StringComparer.Ordinal).ToList();
        if (groups.Count > 1)
            throw new DealModelingException(deal.DealName,
                NotSupportedWithLossFields(deal) +
                $"more than one collateral group (groups {string.Join(", ", groups)}). The notes are " +
                "measured against one group's pool, so classes the groups share would be written down " +
                "by the other group's balance.");

        var forbearance = periods.FirstOrDefault(p =>
            Math.Abs(p.AccumForbearance) > 0.005 || Math.Abs(p.ForbearanceLiquidated) > 0.005 ||
            Math.Abs(p.ForbearanceRecovery) > 0.005 || Math.Abs(p.ForbearanceUnscheduled) > 0.005);
        if (forbearance != null)
            throw new DealModelingException(deal.DealName,
                NotSupportedWithLossFields(deal) +
                $"a forbearance balance (first on {forbearance.CashflowDate:MM/dd/yyyy}). The notes are " +
                "measured against the pool's balance, which leaves forbearance out, so notes sized to " +
                "include it would be written down by it.");
    }

    /// <summary>
    ///     The deal a zero-target turbo or an overPool write-down may be stated on. Each line is a
    ///     shape on which the notes stand above the pool for a reason other than a loss, or on
    ///     which a payment is not what was asked for. A deal outside it is refused as not
    ///     supported, and the list is widened when a deal needs it.
    /// </summary>
    private static void ValidateLossStepShape(IDeal deal, DynamicGroup dynGroup)
    {
        if (deal.WaterfallOrder != WfOrder.Standard)
            throw new DealModelingException(deal.DealName,
                NotSupportedWithLossFields(deal) +
                "an interleaved waterfallOrder. Interleaved, INTEREST pays the principal through the " +
                "principal structures' children, and what it cannot place is left unpaid. State the " +
                "standard order.");

        if (deal.DeferrableNotes is { Count: > 0 })
            throw new DealModelingException(deal.DealName,
                NotSupportedWithLossFields(deal) +
                $"deferrable notes ({string.Join(", ", deal.DeferrableNotes.Select(n => n.Class))}). " +
                "Interest a note defers is added to its balance, which puts the notes above the pool " +
                "by it, and it would be written down the month it is capitalised.");

        // The scheduled structure is required of every deal. With these fields the other two are
        // too: their steps return without paying when no structure is set, and the principal they
        // did not pay would be read as a loss.
        var missing = new[]
        {
            (Source: "unscheduled", Payable: dynGroup.PrepayPayable),
            (Source: "recovery", Payable: dynGroup.RecoveryPayable)
        }.Where(p => p.Payable == null).Select(p => p.Source).ToList();
        if (missing.Count > 0)
            throw new DealModelingException(deal.DealName,
                NotSupportedWithLossFields(deal) +
                $"no structure for {string.Join(" or ", missing)} principal. That principal would reach " +
                "no class, and the notes would stand above the pool by it. State a PRINCIPAL step for " +
                "each source.");
    }

    /// <summary>
    ///     A step is about to measure the notes against the pool, and the period's principal
    ///     totals are given one by one. Principal the period collected and no step has paid, while
    ///     a note still has a balance, would be read as a loss: the pool fell by it and the notes
    ///     did not. Principal a step paid beyond what was collected (a forced paydown pays its class
    ///     in full whatever it is given) puts the notes under the pool by cash the period never had,
    ///     and that gap would absorb later losses. Either way the run stops here.
    /// </summary>
    private static void RefuseUnpaidPrincipal(IDeal deal, DynamicGroup dynGroup, string step, DateTime date,
        params double[] principalTotals)
    {
        // Each total is held to a unit on its own: a pro-rata split drops up to a unit, and the
        // three totals each have their own split, so their sum can pass a unit on a correct deal.
        var overpaid = principalTotals.Where(p => p < -PaymentCheckUnit).Sum(p => -p);
        if (overpaid > 0)
            throw new DealModelingException(deal.DealName,
                $"{step} measures the notes against the pool on {date:MM/dd/yyyy} after the principal " +
                $"steps paid out {overpaid:#,##0.00} more principal than the period collected. The notes " +
                "would stand under the pool by cash the period does not have. Check the principal " +
                "structures for a form that pays more than it is given (a forced paydown).");

        var unpaidPrincipal = principalTotals.Where(p => p > PaymentCheckUnit).Sum();
        if (unpaidPrincipal <= 0 || dynGroup.Balance() <= 0.005)
            return;

        throw new DealModelingException(deal.DealName,
            $"{step} measures the notes against the pool on {date:MM/dd/yyyy} with " +
            $"{unpaidPrincipal:#,##0.00} of the period's principal collected and not paid, while the notes " +
            "still have a balance. The pool fell by that principal and the notes did not, so it would be " +
            "paid out of excess or written down as a loss. Check that each PRINCIPAL step runs ahead of " +
            "this one and that its structure reaches a class with a balance.");
    }

    /// <summary>
    ///     What a WRITEUP step needs (graam-harmony#6199 D7). It measures the notes against the pool
    ///     the way an overPool write-down does, and restores only notes that write-down took, so it
    ///     needs that write-down, after it in the order. The structure it restores is checked by
    ///     <see cref="WriteUpOrder" />.
    /// </summary>
    private static void ValidateWriteUp(IDeal deal, DynamicGroup dynGroup, List<string> executionOrder)
    {
        int IndexOf(string name) => executionOrder.FindIndex(s =>
            string.Equals(s, name, StringComparison.OrdinalIgnoreCase));

        if (deal.WritedownSize != WritedownSize.OverPool)
            throw new DealModelingException(deal.DealName,
                "WRITEUP writes the notes back up by what the pool stands above them, which only a " +
                "WRITEDOWN sized overPool measures. Size the write-down overPool.");

        var writeUpIndex = IndexOf("WRITEUP");
        if (writeUpIndex < 0)
            throw new DealModelingException(deal.DealName,
                "The deal states a WRITEUP step but the execution order has no WRITEUP, so nothing written " +
                "down would ever be written back up. Add WRITEUP to executionOrder, after WRITEDOWN.");

        var writedownIndex = IndexOf("WRITEDOWN");
        if (writedownIndex < 0)
            throw new DealModelingException(deal.DealName,
                "The execution order names WRITEUP and no WRITEDOWN. WRITEUP restores what an overPool " +
                "WRITEDOWN took. Add WRITEDOWN ahead of WRITEUP.");
        if (writedownIndex > writeUpIndex)
            throw new DealModelingException(deal.DealName,
                "WRITEUP runs ahead of WRITEDOWN. It writes the notes back up to the pool once they have been " +
                "paid and written down. Move WRITEUP after WRITEDOWN.");

        if (deal.OcTargetConfig != null)
            throw new DealModelingException(deal.DealName,
                NotSupportedWithLossFields(deal) + "an OC target together with WRITEUP. The pool standing " +
                "above the notes is the overcollateralization the target builds, not a write-down to restore.");

        WriteUpOrder(deal, dynGroup, null);
    }

    /// <summary>
    ///     What WRITEUP restores: the write-down structure in force, read as a tree of notes (graam-harmony#6199
    ///     D7, #6333). A sequence is restored in the reverse of its order; the children of a pro-rata group are
    ///     restored together, pro rata by what each still has written down and not written back up (its
    ///     unreimbursed amount), not by its balance. That is how documents that write classes down pro rata
    ///     between groups reimburse them out of later excess: the groups concurrently, pro rata by each
    ///     group's unreimbursed applied loss amounts, and inside a group in the reverse of its own order.
    /// </summary>
    private abstract class WriteUpNode
    {
        /// <summary>The node's notes, each once.</summary>
        public abstract IEnumerable<DynamicClass> Notes();

        /// <summary>What the node's notes stand written down by and not yet written back up.</summary>
        public double Unreimbursed() => Notes().Sum(Owed);

        /// <summary>Writes the node's notes up by <paramref name="amount" />, at most its unreimbursed amount.</summary>
        public abstract void Restore(DateTime cfDate, double amount);

        /// <summary>A note's unreimbursed write-down; a fraction of a cent reads as nothing.</summary>
        public static double Owed(DynamicClass dc) => dc.CumWritedown > 0.005 ? dc.CumWritedown : 0;
    }

    private sealed class WriteUpNote(DynamicClass note) : WriteUpNode
    {
        public DynamicClass Note { get; } = note;
        public override IEnumerable<DynamicClass> Notes() => new[] { Note };

        public override void Restore(DateTime cfDate, double amount)
        {
            var up = Math.Min(amount, Owed(Note));
            if (up > 0)
                Note.Writeup(cfDate, up);
        }
    }

    /// <summary>A sequence: its last child is restored first, then the one before it.</summary>
    private sealed class WriteUpSequence(List<WriteUpNode> children) : WriteUpNode
    {
        public List<WriteUpNode> Children { get; } = children;
        public override IEnumerable<DynamicClass> Notes() => Children.SelectMany(c => c.Notes());

        public override void Restore(DateTime cfDate, double amount)
        {
            for (var i = Children.Count - 1; i >= 0 && amount > 0; i--)
            {
                var up = Math.Min(amount, Children[i].Unreimbursed());
                if (up <= 0)
                    continue;
                Children[i].Restore(cfDate, up);
                amount -= up;
            }
        }
    }

    /// <summary>A pro-rata group: its children are restored together, by each one's unreimbursed amount.</summary>
    private sealed class WriteUpProRata(List<WriteUpNode> children) : WriteUpNode
    {
        public List<WriteUpNode> Children { get; } = children;
        public override IEnumerable<DynamicClass> Notes() => Children.SelectMany(c => c.Notes());

        public override void Restore(DateTime cfDate, double amount)
        {
            // Read every share before writing any child up: each child's write-up lowers its own.
            var owed = Children.Select(c => c.Unreimbursed()).ToList();
            var total = owed.Sum();
            if (total <= 0)
                return;
            amount = Math.Min(amount, total);
            for (var i = 0; i < Children.Count; i++)
                if (owed[i] > 0)
                    Children[i].Restore(cfDate, amount * owed[i] / total);
        }
    }

    /// <summary>
    ///     The notes WRITEUP restores and how (<see cref="WriteUpNode" />): the write-down structure in force,
    ///     read each time the step runs, since a pay rule can change the write-down structure. It is the one
    ///     source of the write-up's seniority.
    ///     <para>
    ///         Only sequences and pro-rata groups of single classes are accepted (a node with one child counts
    ///         as that child), each note one tranche with nothing sharing its class, each named once. A class
    ///         cut from a note (an exchange class, a notional IO) follows the note's balance through the
    ///         write-down and the write-up alike. Classes that are not notes are passed by: an overPool
    ///         write-down never takes one. Any other structure (shifting interest, a fixed or target amount)
    ///         writes down by a rule the write-up has no reverse for, and is refused; it is widened when a deal
    ///         needs it. A note still written down that the structure no longer names stops the run.
    ///     </para>
    /// </summary>
    private static WriteUpNode WriteUpOrder(IDeal deal, DynamicGroup dynGroup, DateTime? on)
    {
        var when = on.HasValue ? $" on {on:MM/dd/yyyy}" : "";
        var refused = (IPayable?)null;

        // Null for a shape the write-up has no reverse for (kept in `refused`), or for a node holding no note.
        WriteUpNode? Read(IPayable node)
        {
            if (refused != null)
                return null;
            List<WriteUpNode> Children() => node.GetChildren().Select(Read).OfType<WriteUpNode>().ToList();
            switch (node)
            {
                case DynamicClass dc:
                    // A class that is not a note may sit in the structure (a certificate, a zero-balance
                    // residual): an overPool write-down never takes it (PayOverPoolWritedown stops the run if
                    // it does), so there is nothing to restore and the write-up passes it by.
                    return dynGroup.DealClasses?.Contains(dc) == true ? new WriteUpNote(dc) : null;
                case SequentialStructure:
                {
                    var children = Children();
                    return refused != null || children.Count == 0 ? null
                        : children.Count == 1 ? children[0] : new WriteUpSequence(children);
                }
                case ProrataStructure:
                {
                    var children = Children();
                    return refused != null || children.Count == 0 ? null
                        : children.Count == 1 ? children[0] : new WriteUpProRata(children);
                }
                default:
                    refused = node;
                    return null;
            }
        }

        var structure = dynGroup.WritedownPayable;
        var tree = structure == null ? null : Read(structure);
        if (structure == null || refused != null)
            throw new DealModelingException(deal.DealName,
                NotSupportedWithLossFields(deal) + "WRITEUP and a write-down structure that is not built of " +
                $"sequences and pro-rata groups of single classes{when} ({(refused ?? structure)?.GetType().Name ?? "none"}). " +
                "WRITEUP restores a sequence in reverse and a pro-rata group by each member's unreimbursed " +
                "write-down; it has no reverse for another rule. State the write-down as SEQ and PRORATA of " +
                "SINGLE classes.");
        tree ??= new WriteUpSequence(new List<WriteUpNode>());

        var notes = tree.Notes().ToList();
        var duplicate = notes.GroupBy(dc => dc).FirstOrDefault(g => g.Count() > 1)?.Key;
        if (duplicate != null)
            throw new DealModelingException(deal.DealName,
                $"The write-down structure names {duplicate.Tranche.TrancheName} twice{when}. WRITEUP restores " +
                "each class once, from where the write-down names it; name each once.");

        if (deal.DealStructurePseudo is { Count: > 0 })
            throw new DealModelingException(deal.DealName,
                NotSupportedWithLossFields(deal) + "WRITEUP and pseudo classes. A pseudo class is written down " +
                "with its members and the write-up would leave it written down.");

        var named = notes.ToHashSet();
        foreach (var dc in notes)
        {
            var name = dc.Tranche.TrancheName;
            var tranches = dc.DynamicTranches?.Select(dt => dt.Tranche.TrancheName).ToList() ?? new List<string>();
            if (tranches.Count > 1)
                throw new DealModelingException(deal.DealName,
                    NotSupportedWithLossFields(deal) + $"WRITEUP and {name}, a class of more than one tranche " +
                    $"({string.Join(", ", tranches)}){when}. The write-down reaches each tranche and the write-up " +
                    "is stated for one note.");
        }

        var stranded = dynGroup.DealClasses?.FirstOrDefault(dc => dc.CumWritedown > 0.005 && !named.Contains(dc));
        if (stranded != null)
            throw new DealModelingException(deal.DealName,
                $"{stranded.Tranche.TrancheName} stands written down by {stranded.CumWritedown:#,##0.00}{when} and the " +
                "write-down structure in force does not name it, so WRITEUP could never restore it. Name every " +
                "written-down note in the write-down structure.");

        return tree;
    }

    /// <summary>
    ///     A class sent with <c>writtenDown</c> (graam-harmony#6199 Q13): what it had been written down
    ///     by, and not yet written back up, when the run starts. Only WRITEUP and the turbo's pay-back
    ///     read it, and only for a note, so it is refused anywhere else rather than carried unread.
    ///     A class cannot have lost more than it no longer has: the field is at most its original
    ///     balance less its balance at the start. Checked once per group, as its first period opens,
    ///     since every later period has moved the balances.
    /// </summary>
    private static void ValidateStartWrittenDown(IDeal deal, DynamicGroup dynGroup)
    {
        foreach (var dc in dynGroup.DynamicClasses)
        {
            var written = dc.Tranche.WrittenDown;
            if (written == 0)
                continue;
            var name = dc.Tranche.TrancheName;
            if (double.IsNaN(written) || double.IsInfinity(written) || written < 0)
                throw new DealModelingException(deal.DealName,
                    $"{name} states writtenDown {written}. It is what the class had been written down by and " +
                    "not yet written back up when the run starts: zero or more.");
            if (!deal.WritesUp)
                throw new DealModelingException(deal.DealName,
                    $"{name} states writtenDown {written:#,##0.00} on a deal with no WRITEUP step. Only WRITEUP " +
                    "and the turbo's pay-back read it; add WRITEUP or leave the field out.");
            if (dynGroup.DealClasses?.Contains(dc) != true)
                throw new DealModelingException(deal.DealName,
                    $"{name} states writtenDown {written:#,##0.00} and the engine does not count it as a note. " +
                    "WRITEUP writes notes back up; a class that is not one is never written up.");
            var lost = dc.Tranche.OriginalBalance - dc.Balance;
            if (written > lost + PaymentCheckUnit)
                throw new DealModelingException(deal.DealName,
                    $"{name} states writtenDown {written:#,##0.00}, more than it no longer has: its original " +
                    $"balance less its balance at the start is {lost:#,##0.00}.");
        }
    }

    /// <summary>What a zero-target EXCESS_TURBO needs besides its position.</summary>
    private static void ValidateTurboToPool(IDeal deal, DynamicGroup dynGroup, List<string> executionOrder)
    {
        int IndexOf(string name) => executionOrder.FindIndex(s =>
            string.Equals(s, name, StringComparison.OrdinalIgnoreCase));

        var writedownIndex = IndexOf("WRITEDOWN");
        var turboIndex = IndexOf("EXCESS_TURBO");

        if (deal.OcTargetConfig != null)
            throw new DealModelingException(deal.DealName,
                "EXCESS_TURBO states both a target of zero and an OC target. A step pays the notes down " +
                "to the pool or builds overcollateralization, not both.");

        if (turboIndex < 0)
            throw new DealModelingException(deal.DealName,
                "EXCESS_TURBO states a target of zero but the execution order has no EXCESS_TURBO step, " +
                "so excess would never pay the notes down. Add EXCESS_TURBO to executionOrder, ahead of " +
                "WRITEDOWN.");

        // The strip inside INTEREST takes all the interest left after the coupons, so the turbo,
        // which pays out of what INTEREST left, would have nothing to pay the notes with: the loss
        // (and, with WRITEUP, the earlier write-downs) would stay on the bonds while the strip is
        // paid. The strip is paid by EXCESS_RELEASE, after the turbo (graam-harmony#6199 D3).
        var strip = dynGroup.InterestPayable?.Leafs().OfType<DynamicClass>().FirstOrDefault(dc => dc.IsExcessInterest);
        if (strip != null)
            throw new DealModelingException(deal.DealName,
                $"EXCESS_TURBO states a target of zero and the INTEREST structure pays the excess-spread " +
                $"strip {strip.Tranche.TrancheName}, which takes all the interest left after the coupons. The " +
                "turbo would have nothing to pay the notes with. Pay the strip from EXCESS_RELEASE, after " +
                "the turbo, and take it out of INTEREST.");

        // The step pays through the recovery structure as the period's rules leave it, so a
        // structure of its own would be ignored.
        if (dynGroup.TurboPayable != null)
            throw new DealModelingException(deal.DealName,
                "EXCESS_TURBO states a target of zero and a structure of its own. With a target of zero " +
                "the step pays through the recovery structure as each period's rules leave it, as the " +
                "built-in excess-spread rule does. Remove the step's structure (or the SET_TURBO_STRUCT " +
                "rule).");

        // Ahead of a period-loss write-down the turbo pays the loss as principal and the
        // write-down then takes the same loss off the notes again.
        if (deal.WritedownSize == WritedownSize.PeriodLoss && writedownIndex >= 0 && turboIndex < writedownIndex)
            throw new DealModelingException(deal.DealName,
                "EXCESS_TURBO with a target of zero runs ahead of a WRITEDOWN sized periodLoss. The loss " +
                "excess paid as principal would be written down as well. Size the write-down overPool.");
    }

    /// <summary>
    ///     What the group's funded classes stand above the pool's end-of-period balance by, as
    ///     the notes stand when it is called. Notional, exchanged and pseudo classes are not
    ///     funded (<see cref="DynamicGroup.Balance" />). Zero when the notes are at or under the pool.
    /// </summary>
    private static double NotesOverPool(DynamicGroup dynGroup, PeriodCashflows periodCf)
    {
        var overPool = dynGroup.Balance() - dynGroup.PoolTheNotesStandAgainst(periodCf);
        return overPool > 0.005 ? overPool : 0;
    }

    /// <summary>What the notes have been written down by and not yet written back up.</summary>
    private static double WrittenDown(DynamicGroup dynGroup) =>
        dynGroup.DealClasses?.Sum(dc => Math.Max(dc.CumWritedown, 0)) ?? 0;

    /// <summary>
    ///     WRITEUP (graam-harmony#6199 D7): writes the notes written down earlier back up, in the reverse
    ///     of the write-down structure in force (<see cref="WriteUpOrder" />: a sequence reversed, a pro-rata
    ///     group by each member's unreimbursed write-down), by what the pool stands above them, each up to
    ///     what it was written down. Run after
    ///     an overPool WRITEDOWN, it leaves the notes level with the pool whenever enough has come in
    ///     to restore them: principal paid out of excess by the turbo, or a recovery paid as principal
    ///     after the loss was written down.
    /// </summary>
    private static void WriteNotesUpToPool(IDeal deal, DynamicGroup dynGroup, PeriodCashflows periodCf)
    {
        var tree = WriteUpOrder(deal, dynGroup, periodCf.CashflowDate);
        var amount = Math.Min(WrittenDown(dynGroup), dynGroup.PoolTheNotesStandAgainst(periodCf) - dynGroup.Balance());
        if (amount <= 0.005)
            return;
        tree.Restore(periodCf.CashflowDate, amount);
    }

    /// <summary>
    ///     Runs the composable waterfall for a single period using step-based execution.
    ///     Payment order follows the ExecutionOrder from the deal model.
    /// </summary>
    private void RunComposablePeriod(IDeal deal, IRateProvider rateProvider, DynamicGroup dynGroup,
        PeriodCashflows adjPeriodCf, List<TriggerValue> triggerValues, IFormulaExecutor formulaExecutor,
        IPayRuleExecutor payRuleExecutor, List<string> executionOrder)
    {
        // Read before any payment: the penalty shares that depend on balances as the date opened.
        _penaltyOpening = dynGroup.PrepaymentPenaltyAllocation?.OpeningBalances(adjPeriodCf.CashflowDate);
        var cfAlloc = BeginPeriod(deal, dynGroup, adjPeriodCf);
        _paidPastBalance = 0;
        _ocReleasePaid = 0;

        // Notional (IO) tranches track the pool balance, not the principal
        // waterfall. Set their begin balance to the pool's begin balance BEFORE
        // interest so the effective coupon reflects the excess spread on the
        // pool (and never divides by a zero face).
        dynGroup.InitNotionalBalances(adjPeriodCf.BeginBalance, adjPeriodCf.CashflowDate);

        // Track available funds through the waterfall
        var availableInterest = Math.Max(cfAlloc.Interest - adjPeriodCf.InterestWithheld, 0);
        var availableSchedPrin = cfAlloc.SchedPrin;
        var availablePrepayPrin = cfAlloc.PrepayPrin;
        var availableRecovPrin = cfAlloc.RecovPrin;
        var allTranches = dynGroup.DynamicClasses.SelectMany(dc => dc.DynamicTranches).ToList();

        // Set collateral balance variables for use in steps (e.g., OC turbo calculation)
        dynGroup.SetVariable("collat_balance", dynGroup.PoolTheNotesStandAgainst(adjPeriodCf));
        dynGroup.SetVariable("collat_begin_balance", adjPeriodCf.BeginBalance);
        // Read before any of the period's payments, so a class "paid in full" was paid on an
        // earlier Payment Date, as the switch to a deal's second schedule is worded.
        dynGroup.SetVariable("ysoc_amount", YsocAmount(deal, dynGroup, adjPeriodCf.CashflowDate));
        // The same reading for an OC target that steps once named classes are paid in full (or
        // from the first period after a stated date).
        dynGroup.SetVariable("oc_stepped_down", OcSteppedDown(deal, dynGroup, adjPeriodCf.CashflowDate) ? 1 : 0);

        // Start reserve period tracking at beginning of waterfall (before any draws)
        dynGroup.FundsAccount?.StartPeriod();

        // Note: UpdateCertificateBalance is called AFTER principal payments to ensure
        // both pool and note balances are at end-of-period values for correct OC calculation.

        // Cash ledger (only when the run asked for it). Funds are the four running totals plus the
        // principal held back below for the OC release, which leaves them at the start of the
        // period and is paid by EXCESS_TURBO. Cash is what the classes have recorded as paid.
        var ledger = _cashLedger;
        var heldBack = 0.0;
        double Funds() => availableInterest + availableSchedPrin + availablePrepayPrin + availableRecovPrin + heldBack;
        double Cash() => CashRecorded(dynGroup, adjPeriodCf.CashflowDate);
        // What the running totals stand below zero by: cash a step paid out beyond what it held.
        double Overdrawn() => Math.Max(-availableInterest, 0) + Math.Max(-availableSchedPrin, 0) +
                              Math.Max(-availablePrepayPrin, 0) + Math.Max(-availableRecovPrin, 0) +
                              Math.Max(-heldBack, 0);
        var ledgerFunds = Funds();
        var ledgerCash = ledger != null ? Cash() : 0.0;
        var ledgerOverdrawn = 0.0;
        ledger?.Collect(ledgerFunds);

        void Mark(string name)
        {
            if (ledger == null) return;
            var funds = Funds();
            var cash = Cash();
            var overdrawn = Overdrawn();
            ledger.Record(name, adjPeriodCf.CashflowDate, ledgerFunds - funds, cash - ledgerCash, _paidPastBalance,
                overdrawn - ledgerOverdrawn);
            ledgerFunds = funds;
            ledgerCash = cash;
            ledgerOverdrawn = overdrawn;
            _paidPastBalance = 0;
        }

        // OC release: reduce scheduled principal to notes when OC exceeds target,
        // maintaining OC at the target level. This matches auto ABS prospectus mechanics
        // where excess principal above the OC target is released to certificate holders.
        dynGroup.SetVariable("oc_release_amount", 0.0);
        if (deal.OcTargetConfig != null)
        {
            var ocRelease = CalculateOcRelease(deal, dynGroup, adjPeriodCf,
                availableSchedPrin + availablePrepayPrin + availableRecovPrin);
            if (ocRelease > 0)
            {
                var totalPrin = availableSchedPrin + availablePrepayPrin + availableRecovPrin;
                if (totalPrin > 0)
                {
                    var reduction = Math.Min(ocRelease, totalPrin);
                    var ratio = (totalPrin - reduction) / totalPrin;
                    availableSchedPrin *= ratio;
                    availablePrepayPrin *= ratio;
                    availableRecovPrin *= ratio;
                    dynGroup.SetVariable("oc_release_amount", reduction);
                    heldBack = reduction;
                }
            }
        }

        // Pay the excess-servicing IO strip (Class A-IO-S) out of the period
        // servicing fee before the offered-class waterfall. The fee is already
        // removed from collateral interest, so this neither appears in
        // `availableInterest` nor reduces it — it's a redirect of the servicing
        // fee, independent of the execution-order steps below.
        PayExcessServicingStep(dynGroup, rateProvider, adjPeriodCf, allTranches);
        if (ledger != null)
        {
            // The strip is paid out of the servicing fee, which never enters the running totals.
            var cash = Cash();
            var stripPaid = cash - ledgerCash;
            if (Math.Abs(stripPaid) > 0.005)
            {
                ledger.Collect(stripPaid);
                ledger.Record("SERVICING_STRIP", adjPeriodCf.CashflowDate, stripPaid, stripPaid);
            }

            ledgerCash = cash;
        }

        // Excess-spread first-loss applies automatically when an ExcessInterest (XS)
        // strip is present — UNLESS the deal already routes losses through an OC-target
        // or excess-turbo/release path. In those deals the excess spread is trapped to
        // build OC or turbo-pay the notes, and diverting the same excess spread to cover
        // writedowns here would absorb it twice. Defer to that path (skip auto-absorb).
        var excessSpreadFirstLoss = ExcessSpreadFirstLoss(deal, executionOrder);

        // Execute steps in order
        var waterfallOrder = deal.WaterfallOrder;
        var interleavedDone = false;
        var interestDiversionApplied = false;

        // A penalty the collateral collected that no step pays would leave the deal with no error
        // and every class a little short; the step and its allocation come together (validated).
        if (adjPeriodCf.PrepaymentPenalty > 0.005 && dynGroup.PrepaymentPenaltyAllocation == null)
            throw new DealModelingException(deal.DealName,
                $"The collateral collects {adjPeriodCf.PrepaymentPenalty:N2} of prepayment penalties on " +
                $"{adjPeriodCf.CashflowDate:MM/dd/yyyy} but the waterfall pays them to no class. Add a " +
                "PREPAYMENT_PENALTY step naming the classes they are paid to, or send the assets " +
                "without a penalty schedule.");

        foreach (var step in executionOrder)
        {
            // The table decides which names run; the switch below has a case for each.
            if (!StepEffects.ContainsKey(step))
                throw new DealModelingException(deal.DealName,
                    $"executionOrder names '{step}', which no step answers to. A PRINCIPAL step " +
                    "runs as PRINCIPAL_SCHEDULED, PRINCIPAL_UNSCHEDULED or PRINCIPAL_RECOVERY, " +
                    "by its source.");

            switch (step.ToUpperInvariant())
            {
                case "EXPENSE":
                    availableInterest = PayExpensesStep(formulaExecutor, dynGroup, adjPeriodCf, triggerValues,
                        availableInterest);
                    break;

                case "INTEREST":
                    BindDeferrableNotes(deal, dynGroup);
                    if (waterfallOrder != WfOrder.Standard)
                    {
                        // Interleaved mode: handle INTEREST + all PRINCIPAL together on first encounter
                        if (!interleavedDone)
                        {
                            (availableInterest, availableSchedPrin, availablePrepayPrin, availableRecovPrin) =
                                PayInterleavedSteps(deal, dynGroup, rateProvider, adjPeriodCf, cfAlloc,
                                    triggerValues, payRuleExecutor, allTranches, waterfallOrder,
                                    availableInterest, availableSchedPrin, availablePrepayPrin, availableRecovPrin);
                            interleavedDone = true;
                        }
                        // Skip subsequent INTEREST/PRINCIPAL steps — already handled
                        break;
                    }
                    // CLO per-level OC/IC coverage cascade replaces the flat interest
                    // step when configured: pay each level's interest, test coverage,
                    // and divert available interest to senior-first principal on a
                    // failing test — before any junior level's interest.
                    availableInterest = deal.CoverageCascade is { Count: > 0 }
                        ? PayCoverageCascadeInterestStep(deal, dynGroup, rateProvider, adjPeriodCf,
                            availableInterest, allTranches)
                        : PayInterestStep(dynGroup, rateProvider, adjPeriodCf, availableInterest,
                            allTranches, deal.InterestTreatmentEnum);
                    // Expenses the Priority of Payments pays after the notes' interest and coverage
                    // tests — and after the interest diversion test, which therefore runs first.
                    if (deal.ExpensesAfterInterest.Count > 0)
                    {
                        if (!interestDiversionApplied)
                        {
                            availableInterest = ApplyInterestDiversion(deal, dynGroup, adjPeriodCf, availableInterest);
                            interestDiversionApplied = true;
                        }

                        availableInterest = PayExpensesAfterInterest(deal, formulaExecutor, dynGroup, adjPeriodCf,
                            triggerValues, availableInterest);
                    }

                    // What the interest waterfall left unpaid of the senior expenses comes out of
                    // principal proceeds, ahead of the notes' principal.
                    if (deal.ExpensesFromPrincipal.Count > 0)
                        (availableSchedPrin, availablePrepayPrin, availableRecovPrin) = PayExpensesFromPrincipal(
                            deal, dynGroup, adjPeriodCf, availableSchedPrin, availablePrepayPrin, availableRecovPrin);
                    // ... and then the notes' unpaid interest, senior first, still ahead of their principal.
                    if (deal.InterestFromPrincipal.Count > 0)
                        (availableSchedPrin, availablePrepayPrin, availableRecovPrin) = PayInterestFromPrincipal(
                            deal, dynGroup, adjPeriodCf, availableSchedPrin, availablePrepayPrin, availableRecovPrin);
                    // ... and, after the notes, the carried after-interest expenses (only from the
                    // principal the notes no longer need), before the residual.
                    if (deal.PrincipalAfterNotes is { } afterNotes)
                        (availableSchedPrin, availablePrepayPrin, availableRecovPrin) = PayExpensesAfterNotes(
                            afterNotes, dynGroup, adjPeriodCf, availableSchedPrin, availablePrepayPrin, availableRecovPrin);

                    break;

                case "PRINCIPAL_SCHEDULED":
                    if (waterfallOrder != WfOrder.Standard && interleavedDone) break;
                    availableSchedPrin = PayScheduledPrincipalStep(deal, dynGroup, adjPeriodCf, cfAlloc,
                        triggerValues, payRuleExecutor, availableSchedPrin);
                    break;

                case "PRINCIPAL_UNSCHEDULED":
                    if (waterfallOrder != WfOrder.Standard && interleavedDone) break;
                    availablePrepayPrin = PayUnscheduledPrincipalStep(deal, dynGroup, adjPeriodCf, cfAlloc,
                        triggerValues, payRuleExecutor, availablePrepayPrin);
                    break;

                case "PRINCIPAL_RECOVERY":
                    if (waterfallOrder != WfOrder.Standard && interleavedDone) break;
                    availableRecovPrin = PayRecoveryPrincipalStep(deal, dynGroup, adjPeriodCf, cfAlloc,
                        triggerValues, payRuleExecutor, availableRecovPrin);
                    break;

                case "ACCRUAL":
                {
                    // Each accrual (Z) class's coupon, credited to it in INTEREST, is added to its
                    // balance and paid as principal through the structure its Accrual Amount is
                    // directed to (e.g. VA, then the Z). The Z's interest and its negative principal
                    // net to no cash; the classes paid get the accrual as principal. No funds move:
                    // the cash is the interest INTEREST already set aside for the Z.
                    var accruing = dynGroup.AccrualStructures().ToList();
                    if (accruing.Count > 0)
                        PayAccrualStructures(dynGroup, rateProvider, adjPeriodCf, triggerValues, accruing);
                    break;
                }

                case "WRITEDOWN":
                    if (deal.WritedownSize == WritedownSize.OverPool)
                    {
                        RefuseUnpaidPrincipal(deal, dynGroup, "WRITEDOWN sized overPool", adjPeriodCf.CashflowDate,
                            availableSchedPrin, availablePrepayPrin, availableRecovPrin);
                        // overPool replaces the period's loss: principal a step ahead of this one paid
                        // out of excess has already brought the notes down by the loss it covered.
                        PayOverPoolWritedown(deal, dynGroup, adjPeriodCf, excessSpreadFirstLoss);
                    }
                    else
                    {
                        PayWritedownStep(dynGroup, adjPeriodCf, cfAlloc.Writedown, excessSpreadFirstLoss);
                    }

                    break;

                case "WRITEUP":
                    WriteNotesUpToPool(deal, dynGroup, adjPeriodCf);
                    break;

                case "MODIFICATION_LOSS":
                    PayModificationLossStep(deal, dynGroup, rateProvider, adjPeriodCf, allTranches,
                        excessSpreadFirstLoss);
                    break;

                case "PREPAYMENT_PENALTY":
                    // Shares on balances after the date's payments: paid by PayPenaltiesAfterPayments.
                    if (dynGroup.PrepaymentPenaltyAllocation is { PaidAfterPayments: true })
                        continue;
                    // The penalties are cash of their own, collected and paid in this step: the
                    // ledger takes them in here, so the step's line shows them used and paid.
                    if (ledger != null && adjPeriodCf.PrepaymentPenalty != 0)
                    {
                        ledger.Collect(adjPeriodCf.PrepaymentPenalty);
                        ledgerFunds += adjPeriodCf.PrepaymentPenalty;
                    }

                    // Mark, after the switch, books the step: funds used (the penalties) and cash paid.
                    PayPrepaymentPenaltyStep(dynGroup, adjPeriodCf);
                    break;

                case "RESERVE_DEPOSIT":
                    availableInterest = PayReserveDepositStep(dynGroup, adjPeriodCf, availableInterest);
                    break;

                case "EXCESS_TURBO":
                    if (deal.ExcessTurboToPool)
                        RefuseUnpaidPrincipal(deal, dynGroup, "EXCESS_TURBO with a target of zero",
                            adjPeriodCf.CashflowDate, availableSchedPrin, availablePrepayPrin, availableRecovPrin);
                    availableInterest = PayExcessTurboStep(deal, dynGroup, adjPeriodCf, availableInterest,
                        rateProvider, allTranches);
                    break;

                case "EXCESS":
                case "EXCESS_RELEASE":
                    if (!interestDiversionApplied)
                    {
                        availableInterest = ApplyInterestDiversion(deal, dynGroup, adjPeriodCf, availableInterest);
                        interestDiversionApplied = true;
                    }

                    PayExcessReleaseStep(dynGroup, adjPeriodCf, availableInterest);
                    // The release pays out what was left. A negative total is an overdraft an
                    // earlier step made; the release pays nothing and the overdraft stands.
                    availableInterest = Math.Min(availableInterest, 0);
                    break;

                case "SUPPLEMENTAL_REDUCTION":
                    availableSchedPrin = PaySupplementalReductionStep(dynGroup, adjPeriodCf, availableSchedPrin);
                    break;

                case "CAP_CARRYOVER":
                    availableInterest = PayCapCarryoverStep(dynGroup, adjPeriodCf, availableInterest);
                    break;

                default:
                    throw new InvalidOperationException(
                        $"The step table lists '{step}' and the step switch has no case for it.");
            }

            // The turbo is the step that pays the principal held back for the OC release.
            if (heldBack > 0 && step.Equals("EXCESS_TURBO", StringComparison.OrdinalIgnoreCase))
            {
                heldBack = Math.Max(heldBack - _ocReleasePaid, 0);
                _ocReleasePaid = 0;
            }
            Mark(step.ToUpperInvariant());
        }

        // Applied Realized Loss: what the notes still stand above the pool by, after every payment
        // and collateral-loss writedown of the period, is written down in the writedown order.
        // With no losses that is the principal a fee was paid out of ahead of the notes: the pool
        // fell by it and the notes did not. Left alone, the last class was paid less principal
        // than its balance and ended a no-loss run unretired.
        if (deal.WriteNotesDownToPool && dynGroup.WritedownPayable != null)
        {
            var overPool = NotesOverPool(dynGroup, adjPeriodCf);
            if (overPool > 0)
            {
                ZeroCertificatesUnderNotesOverPool(dynGroup);
                dynGroup.WritedownPayable.PayWritedown(null, adjPeriodCf.CashflowDate, overPool, () => { });
            }
        }

        // Update Certificate tranche balance to reflect current OC (Pool - Notes)
        // Called AFTER all principal payments so both pool and note balances are at end-of-period values
        dynGroup.UpdateCertificateBalance(dynGroup.PoolTheNotesStandAgainst(adjPeriodCf), adjPeriodCf.CashflowDate);

        // What was held back for a release nothing paid is the certificate's, and so is the
        // principal the steps left once the notes are gone. Both are paid here, as cash. They
        // used to be left in the running totals on the footing that the certificate's balance
        // falling would show them: the fall was booked as principal whether or not there was cash
        // behind it (a loss eating the OC), and cash with no fall behind it (a certificate
        // standing at zero) was shown to no one.
        //
        // While a note still has a balance, principal the steps left is not the certificate's:
        // the deal's structures could not place it, and the ledger reports it as left.
        var notesOutstanding = dynGroup.Balance() > 0.005;
        var principalSteps = availableSchedPrin + availablePrepayPrin + availableRecovPrin;
        var toCertificate = PayCertificate(dynGroup, adjPeriodCf,
            (notesOutstanding ? 0 : Math.Max(principalSteps, 0)) + Math.Max(heldBack, 0));
        if (toCertificate > 0)
        {
            if (!notesOutstanding && principalSteps > 0)
                availableSchedPrin = availablePrepayPrin = availableRecovPrin = 0;
            heldBack = Math.Min(heldBack, 0);
            Mark("CERTIFICATE");
        }

        // Settle notional (IO) tranches to the pool's end balance so the
        // notional amortizes with the pool (real WAL); the IO holder gets no
        // principal cash.
        dynGroup.SettleNotionalBalances(adjPeriodCf.Balance, adjPeriodCf.CashflowDate);

        // REMIC Residual (Class R) catch-all — runs AFTER the certificate. The
        // Residual is non-economic: in a well-formed deal it stays ~0, and a
        // non-zero value is a deliberate red flag that cash went unclaimed.
        //  - Interest: the certificate path only ever handles principal, so any
        //    leftover interest (no XS sweep, no excess step consumed it) is
        //    genuinely unallocated and lands here — no double-count.
        //  - Principal: only on a deal with no certificate. With one, the principal left was paid
        //    to it above once the notes were gone, and is left (and reported) while they are not.
        var hasCertificate = dynGroup.DynamicClasses.Any(dc => dc.Tranche.TrancheTypeEnum == TrancheTypeEnum.Certificate);
        var residualPrincipal = hasCertificate ? 0.0 : availableSchedPrin + availablePrepayPrin + availableRecovPrin;
        if (!interestDiversionApplied)
        {
            availableInterest = ApplyInterestDiversion(deal, dynGroup, adjPeriodCf, availableInterest);
            // Interest diverted here buys collateral: it leaves the running total after the last
            // step and is paid to no class, so it gets a line of its own.
            if (ledger != null && Math.Abs(Funds() - ledgerFunds) > 0.005)
                Mark("INTEREST_DIVERSION");
        }

        // The certificate's balance was rewritten just above, so measure the residual from here.
        var cashBeforeResidual = ledger != null ? Cash() : 0.0;
        CreditResidual(dynGroup, adjPeriodCf, availableInterest, residualPrincipal);

        if (ledger != null)
        {
            // What the residual class took, and what was left with no class to take it.
            var credited = Cash() - cashBeforeResidual;
            var residualTakes = dynGroup.DynamicClasses.Any(dc => dc.IsResidual && dc.DynamicTranches.Any());
            var principalLeft = availableSchedPrin + availablePrepayPrin + availableRecovPrin;
            // The residual takes what is left when it is more than nothing; a negative total is
            // an overdraft, which no class takes. Principal held back for a release nothing paid
            // is the certificate's, and is held here only on a deal with no certificate.
            var interestReported = residualTakes && availableInterest > 0.005 ? 0 : availableInterest;
            var residualTookPrincipal = residualTakes && !hasCertificate && principalLeft > 0.005;
            // Taking the principal totals' sum, the residual also settles an overdraft one of
            // them stood at (another total's cash covered it), as the certificate's line does.
            var settled = residualTookPrincipal
                ? Math.Max(-availableSchedPrin, 0) + Math.Max(-availablePrepayPrin, 0) + Math.Max(-availableRecovPrin, 0)
                : 0.0;
            ledger.Record("RESIDUAL", adjPeriodCf.CashflowDate, credited, credited, 0, -settled);
            // What no class took is reported total by total: an overdraft on one does not hide
            // principal left on another.
            if (residualTookPrincipal)
                ledger.Leftover(interestReported, heldBack);
            else
                ledger.Leftover(interestReported, availableSchedPrin, availablePrepayPrin, availableRecovPrin, heldBack);
        }
    }

    /// <summary>
    ///     The cash the response will show as paid for this pay date, plus what the funds account
    ///     holds. It never creates a cashflow row. It reads each class where the response reads
    ///     it (<see cref="GraamFlows.Util.DynamicClassExtensions.CreateDealCashflows" /> and the
    ///     response mapping), because cash recorded anywhere else never reaches a reader:
    ///     a certificate is reported from its class row; the funds account's tranche rows are
    ///     dropped, so cash released to a class typed as the funds account reaches no reader;
    ///     every other class, expenses included, is reported from its tranche rows. A notional or
    ///     pseudo class is paid real cash. An exchanged class repeats
    ///     its components' cash, but it is paid after every group's steps have run, so it holds
    ///     nothing while a step is being measured.
    /// </summary>
    private static double CashRecorded(DynamicGroup dynGroup, DateTime cashflowDate)
    {
        static double Row(DynamicClass dc, DateTime date) =>
            dc.Cashflows.TryGetValue(dc.AdjustedCashflowDate(date), out var cf)
                ? cf.Interest + cf.Expense + cf.ScheduledPrincipal + cf.UnscheduledPrincipal
                : 0.0;

        var sum = 0.0;
        foreach (var dc in dynGroup.DynamicClasses)
        {
            // The funds account is counted by what it holds, below. Its class row books the
            // period's deposits and withdrawals in the principal and interest columns, which is
            // bookkeeping, and its tranche rows are dropped from the response.
            if (ReferenceEquals(dc, dynGroup.FundsAccount))
                continue;
            if (dc.Tranche.TrancheTypeEnum == TrancheTypeEnum.Certificate)
                sum += Row(dc, cashflowDate);
            else
                foreach (var dt in dc.DynamicTranches)
                    sum += Row(dt, cashflowDate);
        }

        if (dynGroup.FundsAccount != null)
            sum += dynGroup.FundsAccount.AccountBalance;
        return sum;
    }

    /// <summary>
    /// Book any cash left unclaimed at the end of the period onto the non-economic
    /// REMIC Residual (Class R). No-op when the group has no Residual class or when
    /// nothing is left over. A genuine distribution error (cash stranded while a
    /// funded note is still owed) is already caught inside the principal cascade
    /// (SequentialStructure), so anything reaching here is a legitimate — and, for a
    /// well-formed deal, ~0 — residual amount.
    /// </summary>
    /// <summary>
    ///     Pays a certificate class the principal it is owed at the end of the period, on its class
    ///     row, where the response reads a certificate. Returns what was paid: nothing on a deal
    ///     with no certificate.
    /// </summary>
    private static double PayCertificate(DynamicGroup dynGroup, PeriodCashflows periodCf, double principalLeft)
    {
        if (principalLeft <= 0.005)
            return 0;
        // With more than one certificate class, the first the release structure names, in the
        // release's own order (the order the release step pays its interest in); else the first.
        // (Each carries the whole overcollateralization as its balance, so the balance cannot say
        // which.)
        var certificates = dynGroup.DynamicClasses
            .Where(dc => dc.Tranche.TrancheTypeEnum == TrancheTypeEnum.Certificate).ToList();
        if (certificates.Count == 0)
            return 0;
        var certificate = ReleaseRecipientsInOrder(dynGroup.ReleasePayable ?? dynGroup.ExcessPayable)
            .FirstOrDefault(certificates.Contains) ?? certificates[0];
        certificate.GetCashflow(periodCf.CashflowDate).ScheduledPrincipal += principalLeft;
        return principalLeft;
    }

    private void CreditResidual(DynamicGroup dynGroup, PeriodCashflows periodCf,
        double leftoverInterest, double leftoverPrincipal)
    {
        if (leftoverInterest <= 0.005 && leftoverPrincipal <= 0.005)
            return;

        var dynTran = dynGroup.DynamicClasses
            .FirstOrDefault(dc => dc.IsResidual)?.DynamicTranches.FirstOrDefault();
        if (dynTran == null)
            return;

        var cf = dynTran.GetCashflow(periodCf.CashflowDate);
        if (leftoverInterest > 0)
            cf.Interest += leftoverInterest;
        if (leftoverPrincipal > 0)
            cf.UnscheduledPrincipal += leftoverPrincipal;
    }

    /// <summary>
    /// Draw from reserve account to cover a shortfall.
    /// Returns the amount actually drawn (may be less than shortfall if reserve insufficient).
    /// </summary>
    /// <summary>
    ///     Principal paid to classes beyond what their balances fell by since the ledger's last
    ///     line. The cash is spent either way; this keeps the overpayment in sight.
    /// </summary>
    private double _paidPastBalance;

    /// <summary>What the OC release paid out of the principal held back for it, this period.</summary>
    private double _ocReleasePaid;

    /// <summary>
    ///     What a step spends on a principal payment: the cash the payable reports it paid. Not
    ///     what a balance fell by, which is a different number whenever a class is paid more than
    ///     it holds or a class outside the measured set is paid.
    /// </summary>
    private double Spend(PrincipalReceipt receipt)
    {
        _paidPastBalance += receipt.PastBalance;
        return receipt.Paid;
    }

    private double DrawFromReserve(DynamicGroup dynGroup, double shortfall)
    {
        if (shortfall <= 0) return 0;
        var reserve = dynGroup.FundsAccount;
        if (reserve == null) return 0;
        return reserve.Debit(shortfall);
    }

    /// <summary>
    ///     Pay expenses from available interest (and reserve if needed), returning remaining funds.
    /// </summary>
    private Dictionary<string, double> _unpaidAfterInterest = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    ///     Pay the carried unpaid amount of <paramref name="cfg" />'s after-interest expenses from the
    ///     principal left once its notes are repaid in full — after the notes, before the residual (a
    ///     CLO's clause paying, after the Reinvestment Period, an unpaid Subordinated Collateral
    ///     Management Fee). Drawn from recoveries, then unscheduled, then scheduled principal, the last
    ///     principal the residual would have received.
    /// </summary>
    private (double Sched, double Prepay, double Recov) PayExpensesAfterNotes(PrincipalAfterNotesConfig cfg,
        DynamicGroup dynGroup, PeriodCashflows periodCf, double sched, double prepay, double recov)
    {
        if (cfg.FromDate is { } from && periodCf.CashflowDate < from)
            return (sched, prepay, recov);
        var notesOwed = cfg.Notes.Sum(n => dynGroup.ClassByName(n)?.Balance ?? 0.0);
        var surplus = Math.Max(sched, 0.0) + Math.Max(prepay, 0.0) + Math.Max(recov, 0.0) - notesOwed;
        if (surplus < 0.005)
            return (sched, prepay, recov);
        var byName = dynGroup.ExpenseClasses.SelectMany(dc => dc.DynamicTranches)
            .ToDictionary(e => e.Tranche.TrancheName, StringComparer.OrdinalIgnoreCase);
        foreach (var name in cfg.Expenses)
        {
            if (!byName.TryGetValue(name, out var ec) || !_unpaidAfterInterest.TryGetValue(name, out var unpaid) ||
                unpaid < 0.005 || surplus < 0.005)
                continue;
            var pay = Math.Min(unpaid, surplus);
            surplus -= pay;
            var left = pay;
            var fromRecov = Math.Min(left, Math.Max(recov, 0.0)); recov -= fromRecov; left -= fromRecov;
            var fromPrepay = Math.Min(left, Math.Max(prepay, 0.0)); prepay -= fromPrepay; left -= fromPrepay;
            var fromSched = Math.Min(left, Math.Max(sched, 0.0)); sched -= fromSched;
            ec.PayExpense(periodCf.CashflowDate, pay, -pay);
            _unpaidAfterInterest[name] = unpaid - pay;
            periodCf.Expenses += pay;
        }

        return (sched, prepay, recov);
    }

    /// <summary>This period's unpaid amount of each head-of-waterfall expense.</summary>
    private Dictionary<string, double> _headShortfall = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    ///     Pay what the interest waterfall left unpaid of the deal's <see cref="IDeal.ExpensesFromPrincipal" />
    ///     from this period's principal proceeds — scheduled, then unscheduled, then recoveries — ahead of
    ///     the notes' principal (a CLO's Principal Priority of Payments clause (A)). Measured against a
    ///     reference model on a deal's last Payment Date, when interest ran out: the reference paid the
    ///     Administrative Expenses at the cap and the senior management fee in full; paid only from
    ///     interest, half the one and none of the other was paid, and the residual kept the difference.
    /// </summary>
    private (double Sched, double Prepay, double Recov) PayExpensesFromPrincipal(IDeal deal, DynamicGroup dynGroup,
        PeriodCashflows periodCf, double sched, double prepay, double recov)
    {
        var byName = dynGroup.ExpenseClasses.SelectMany(dc => dc.DynamicTranches)
            .ToDictionary(e => e.Tranche.TrancheName, StringComparer.OrdinalIgnoreCase);
        foreach (var name in deal.ExpensesFromPrincipal)
        {
            if (!byName.TryGetValue(name, out var ec) || !_headShortfall.TryGetValue(name, out var unpaid) ||
                unpaid < 0.005)
                continue;
            var paid = TakeFromPrincipal(unpaid, ref sched, ref prepay, ref recov);
            if (paid <= 0) continue;
            ec.PayExpense(periodCf.CashflowDate, paid, -paid);
            _headShortfall[name] = unpaid - paid;
            periodCf.Expenses += paid;
        }

        return (sched, prepay, recov);
    }

    /// <summary>
    ///     Pay the named classes' unpaid interest (<see cref="TrancheCashflow.AccumInterestShortfall" />)
    ///     from principal proceeds, senior first, ahead of the notes' principal — a CLO's Principal
    ///     Priority of Payments clause (A) (the Class A and B interest the interest proceeds left
    ///     unpaid) and its Controlling Class clauses. Booked as interest, a shortfall repaid. Measured on
    ///     a deal's last Payment Date, when the collateral's final quarter of interest ran short: a
    ///     senior class's unpaid coupon was carried past its final principal payment, never paid, and
    ///     the residual took it.
    /// </summary>
    private (double Sched, double Prepay, double Recov) PayInterestFromPrincipal(IDeal deal, DynamicGroup dynGroup,
        PeriodCashflows periodCf, double sched, double prepay, double recov)
    {
        var cfDate = periodCf.CashflowDate;
        foreach (var name in deal.InterestFromPrincipal)
        {
            // A class in another group is paid by that group's waterfall.
            var cls = dynGroup.ClassByName(name);
            if (cls == null)
                continue;
            var unpaid = cls.DynamicTranches.Sum(t => Math.Max(0, t.GetCashflow(cfDate).AccumInterestShortfall));
            var available = Math.Max(sched, 0.0) + Math.Max(prepay, 0.0) + Math.Max(recov, 0.0);
            // The class takes what it can (a sub-cent share is skipped), and exactly that is drawn.
            var paid = cls.PayInterestShortfall(cfDate, Math.Min(unpaid, available));
            TakeFromPrincipal(paid, ref sched, ref prepay, ref recov);
        }

        return (sched, prepay, recov);
    }

    /// <summary>Draw up to <paramref name="want" /> from principal proceeds: scheduled, then unscheduled, then recoveries.</summary>
    private static double TakeFromPrincipal(double want, ref double sched, ref double prepay, ref double recov)
    {
        var fromSched = Math.Min(want, Math.Max(sched, 0.0));
        sched -= fromSched;
        var fromPrepay = Math.Min(want - fromSched, Math.Max(prepay, 0.0));
        prepay -= fromPrepay;
        var fromRecov = Math.Min(want - fromSched - fromPrepay, Math.Max(recov, 0.0));
        recov -= fromRecov;
        return fromSched + fromPrepay + fromRecov;
    }

    /// <summary>
    ///     Pay the deal's <see cref="IDeal.ExpensesAfterInterest" />, in the order named, from the
    ///     interest left after the notes and the coverage tests. An expense not paid in full carries
    ///     the rest, paid ahead of its own on the next Payment Date (an indenture's "accrued and unpaid"
    ///     fee). A CLO's subordinated management fee paid at the head of the waterfall was paid ahead of
    ///     the junior notes' interest: measured against a reference model in a stressed run, Class E
    ///     came up short each quarter the residual interest could not cover the fee.
    /// </summary>
    private double PayExpensesAfterInterest(IDeal deal, IFormulaExecutor formulaExecutor, DynamicGroup dynGroup,
        PeriodCashflows periodCf, List<TriggerValue> triggerValues, double availableInterest)
    {
        var byName = dynGroup.ExpenseClasses.SelectMany(dc => dc.DynamicTranches)
            .ToDictionary(e => e.Tranche.TrancheName, StringComparer.OrdinalIgnoreCase);
        var paidTotal = 0.0;
        foreach (var name in deal.ExpensesAfterInterest)
        {
            if (!byName.TryGetValue(name, out var ec))
                continue;
            var functionName = RulesBuilder.GetTrancheCpnFormulaName(ec.Tranche);
            formulaExecutor.Reset(null, triggerValues, dynGroup, periodCf, Enumerable.Repeat(ec, 1));
            var due = formulaExecutor.EvaluateDouble(functionName)
                      + (_unpaidAfterInterest.TryGetValue(name, out var carried) ? carried : 0.0);
            var paid = Math.Min(due, Math.Max(availableInterest, 0.0));
            availableInterest -= paid;
            paidTotal += paid;
            _unpaidAfterInterest[name] = due - paid;
            ec.PayExpense(periodCf.CashflowDate, paid, due - paid);
        }

        periodCf.Expenses += paidTotal;
        return availableInterest;
    }

    private double PayExpensesStep(IFormulaExecutor formulaExecutor, DynamicGroup dynGroup,
        PeriodCashflows periodCf, List<TriggerValue> triggerValues, double availableInterest)
    {
        var netInterest = availableInterest;

        var afterInterest = dynGroup.Deal.ExpensesAfterInterest;
        var expenses = dynGroup.ExpenseClasses.SelectMany(dc => dc.DynamicTranches).OrderBy(e => e.Tranche.TrancheName)
            .Where(ec => !afterInterest.Contains(ec.Tranche.TrancheName, StringComparer.OrdinalIgnoreCase))
            .Sum(ec =>
            {
                var functionName = RulesBuilder.GetTrancheCpnFormulaName(ec.Tranche);
                formulaExecutor.Reset(null, triggerValues, dynGroup, periodCf, Enumerable.Repeat(ec, 1));
                var expenseDue = formulaExecutor.EvaluateDouble(functionName);

                // Pay from available interest first
                var paidFromInterest = Math.Min(expenseDue, netInterest);
                netInterest -= paidFromInterest;

                // Cover shortfall from reserve if needed
                var shortfall = expenseDue - paidFromInterest;
                var paidFromReserve = DrawFromReserve(dynGroup, shortfall);

                var totalPaid = paidFromInterest + paidFromReserve;
                var remainingShortfall = expenseDue - totalPaid;
                _headShortfall[ec.Tranche.TrancheName] = remainingShortfall;

                ec.PayExpense(periodCf.CashflowDate, totalPaid, remainingShortfall);

                return totalPaid;
            });

        // Compute effective WAC after expenses
        // `+ periodCf.UnAdvancedInterest` was here, and it was the exact algebraic
        // inverse of the delinquency docking the amortizer used to apply: interest
        // arrived short by `interest * dq * (1 - adv)` and this added it straight
        // back, reconstructing the contractual net WAC. With the docking gone
        // (graam-harmony #4481 §1.1) the add-back is uncompensated and inflates
        // eff_wac by `1 + dq * (1 - adv)` — +113bp at dq=20/adv=0, which un-caps
        // every `MIN(fixed, eff_wac)` tranche whose fixed rate sits in that band.
        // This is a CASH path, not disclosure: eff_wac is the net-WAC cap exposed
        // to the rules engine (RulesHost.cs:101).
        var wac = 1200 * (periodCf.Interest - periodCf.ServiceFee - expenses) /
                  periodCf.BeginBalance;
        periodCf.Expenses = expenses;
        periodCf.EffectiveWac = wac;

        return netInterest;
    }

    /// <summary>
    ///     Pay interest via InterestPayable (with reserve draw for shortfalls), returning remaining funds.
    ///     For Guaranteed interest treatment, each tranche gets its full coupon regardless of available funds.
    /// </summary>
    private double PayInterestStep(DynamicGroup dynGroup, IRateProvider rateProvider,
        PeriodCashflows periodCf, double availableInterest, List<DynamicTranche> allTranches,
        InterestTreatmentEnum interestTreatment = InterestTreatmentEnum.Collateral)
    {
        if (dynGroup.InterestPayable == null)
            return availableInterest;

        // Calculate total interest due
        var interestDue = dynGroup.InterestPayable.InterestDue(periodCf.CashflowDate, rateProvider, allTranches);

        if (interestTreatment == InterestTreatmentEnum.Guaranteed)
        {
            // Guaranteed: pay full coupon to every tranche regardless of available pool interest.
            // Shortfall is covered by the servicer/guarantor (e.g., Freddie Mac for STACR).
            dynGroup.InterestPayable.PayInterest(null, periodCf.CashflowDate,
                interestDue, rateProvider, allTranches);

            // Pool interest is still consumed — but any shortfall doesn't reduce available funds below zero
            return Math.Max(0, availableInterest - interestDue);
        }

        // Collateral: pay from available interest, draw reserve for shortfalls
        var paidFromAvailable = Math.Min(availableInterest, interestDue);
        var shortfall = interestDue - paidFromAvailable;

        // Draw from reserve to cover shortfall
        var paidFromReserve = DrawFromReserve(dynGroup, shortfall);

        // Pass ALL available interest (plus any reserve top-up) into the
        // structure — not just the coupon due — so a terminal ResidualInterest
        // tranche (XS / excess spread) can sweep whatever is left after the
        // coupon-bearing classes. Coupon classes still take only their due, so
        // with no residual sweeper the excess flows back unchanged via the
        // PayInterest return value (Payscen TrancheAllocator parity).
        var totalFundsForInterest = availableInterest + paidFromReserve;
        var paid = dynGroup.InterestPayable.PayInterest(null, periodCf.CashflowDate,
            totalFundsForInterest, rateProvider, allTranches);

        // Remaining = available pool interest not consumed (reserve top-up isn't
        // pool money, so exclude it from what we treat as "paid from available").
        var paidFromPool = Math.Max(0, paid - paidFromReserve);
        return availableInterest - paidFromPool;
    }

    /// <summary>
    ///     Deal-variable name of the adjusted collateral principal amount — the CLO
    ///     OC numerator. Supplied by harmony as a scheduled/deal variable when the
    ///     deal carries CCC-haircut / defaulted-asset adjustments (the engine stays
    ///     ratings-agnostic); absent, the OC numerator falls back to the period-end
    ///     collateral balance.
    /// </summary>
    private const string AcpaVariableName = "ACPA";

    /// <summary>
    ///     CLO per-level OC/IC coverage cascade — replaces the flat INTEREST step
    ///     when <see cref="IDeal.CoverageCascade" /> is configured. Per level, in
    ///     senior→junior order (mirrors the validated reference model,
    ///     graam-harmony clo/reference_model.py::forward_sim):
    ///     1. pay the level's note interest (the classes new at this level — the
    ///        Tranches lists are cumulative);
    ///     2. test OC(L) = numerator / Σ BALANCE(level's Tranches) ×100 vs the
    ///        level's ocTriggerPct, and IC(L) = period collateral interest
    ///        collected / period interest due on the level's Tranches ×100 vs
    ///        icTriggerPct (IC ratios are computed up-front, before any note
    ///        interest or diversion moves, like the reference model's ic_now);
    ///     3. on a failing test, divert available interest — up to the cure
    ///        amount max(0, Σ BALANCE − numerator/(ocTriggerPct/100)) for an OC
    ///        failure, or the remaining-interest sweep for an IC-only failure —
    ///        to SEQUENTIAL senior-first principal paydown of the note stack,
    ///        before any junior level's interest.
    ///     Remaining interest then continues down the normal interest structure
    ///     (junior/sub interest, residual sweep) in structure order.
    ///     Per-level results are recorded as trigger results ("OC_{level}" /
    ///     "IC_{level}") and the period's total diversion in the
    ///     "coverage_diverted" variable. Collateral interest treatment only (no
    ///     reserve draw / no Guaranteed top-up — CLO notes are unguaranteed).
    /// </summary>
    private double CoverageNumerator(IDeal deal, DynamicGroup dynGroup, PeriodCashflows periodCf) =>
        DealCarriesVariable(deal, AcpaVariableName)
            ? dynGroup.GetVariable(AcpaVariableName, periodCf.CashflowDate)
            : periodCf.Balance + periodCf.ScheduledPrincipal
              + periodCf.UnscheduledPrincipal + periodCf.RecoveryPrincipal
              // Measured before the Payment Date's purchase: its proceeds at cash, not face.
              - periodCf.PurchaseDiscount;

    /// <summary>
    ///     Mark each <see cref="IDeal.DeferrableNotes" /> class in this group with its Priority Classes
    ///     (<see cref="DynamicClass.DeferrablePriorityClasses" />).
    /// </summary>
    private static void BindDeferrableNotes(IDeal deal, DynamicGroup dynGroup)
    {
        foreach (var note in deal.DeferrableNotes)
        {
            var cls = dynGroup.ClassByName(note.Class);
            if (cls == null)
                continue;
            // Its Priority Classes rank senior to it in the same Priority of Payments; one in another
            // group is a misconfiguration, so it fails rather than reading as never outstanding.
            cls.DeferrablePriorityClasses = note.PriorityClasses.Select(name => dynGroup.ClassByName(name)
                ?? throw new DealModelingException(deal.DealName,
                    $"deferrableNotes: priority class {name} of {note.Class} is not in group {dynGroup.GroupNum}."))
                .ToList();
        }
    }

    /// <summary>
    ///     The reinvestment-period interest diversion test (<see cref="InterestDiversionConfig" />):
    ///     run on the interest left after every note's interest and the coverage tests, before the
    ///     residual. On a failing Payment Date the lesser of the cap and the cure leaves the
    ///     waterfall — it buys collateral, which the caller's reinvestment loop books on the next
    ///     pass (<c>CfCore.RunReinvestingWaterfall</c>). The ratio excludes collateral that very
    ///     cure bought on this date (<see cref="PeriodCashflows.AdditionalPurchaseFace" />), so the
    ///     test reads the same before and after its purchase is booked and the passes settle.
    /// </summary>
    private double ApplyInterestDiversion(IDeal deal, DynamicGroup dynGroup, PeriodCashflows periodCf,
        double availableInterest)
    {
        if (deal.InterestDiversion is not { } cfg || availableInterest <= 0.005)
            return availableInterest;
        var date = periodCf.CashflowDate;
        if (date > cfg.EndDate)
            return availableInterest;

        // The test belongs to the group holding its classes; another group skips it. A group
        // holding SOME of them is a misconfiguration (a ratio over half a stack), so it fails.
        var found = cfg.Tranches.Select(name => (name, cls: dynGroup.ClassByName(name))).ToList();
        if (found.All(f => f.cls == null))
            return availableInterest;
        var missing = found.Where(f => f.cls == null).Select(f => f.name).ToList();
        if (missing.Count > 0)
            throw new DealModelingException(deal.DealName,
                $"interestDiversion references class(es) not in group {dynGroup.GroupNum}: {string.Join(", ", missing)}.");
        var classes = found.Select(f => f.cls!).Distinct().ToList();

        var denom = classes.Sum(c => c.Balance);
        if (denom <= 0.005)
            return availableInterest;
        var numerator = CoverageNumerator(deal, dynGroup, periodCf) - periodCf.AdditionalPurchaseFace;
        var ratioPct = numerator / denom * 100.0;
        if (ratioPct >= cfg.TriggerPct)
            return availableInterest;

        var cureCash = (cfg.TriggerPct / 100.0 * denom - numerator) * cfg.PurchasePricePct / 100.0;
        var diverted = Math.Min(cfg.MaxPctOfInterest / 100.0 * availableInterest, cureCash);
        _interestDiversions.Add(new InterestDiversionResult
        {
            Date = date, RatioPct = ratioPct, CureCash = cureCash, Diverted = diverted
        });
        return availableInterest - diverted;
    }

    private double PayCoverageCascadeInterestStep(IDeal deal, DynamicGroup dynGroup,
        IRateProvider rateProvider, PeriodCashflows periodCf, double availableInterest,
        List<DynamicTranche> allTranches)
    {
        var cascade = deal.CoverageCascade!;
        var cfDate = periodCf.CashflowDate;

        // Resolve each level's classes once, failing loudly on an unknown name.
        var levelClasses = new List<List<DynamicClass>>(cascade.Count);
        foreach (var level in cascade)
        {
            var classes = new List<DynamicClass>();
            foreach (var name in level.Tranches)
            {
                var cls = dynGroup.ClassByName(name);
                if (cls == null)
                    throw new DealModelingException(deal.DealName,
                        $"CoverageCascade level '{level.Level}' references unknown class '{name}'.");
                if (!classes.Contains(cls))
                    classes.Add(cls);
            }

            levelClasses.Add(classes);
        }

        // OC numerator: the ACPA scheduled/deal variable when the deal carries one
        // (per-date), else the Collateral Principal Amount — the period-end
        // collateral balance PLUS this period's principal collections (scheduled,
        // unscheduled, recoveries). Indentures include principal proceeds held in
        // the collection account, and the cash is real: it redeems notes later
        // this same payment date. Without it the test understates coverage by one
        // period's collections all deal long and reads 0% on the final payment
        // date (the whole pool is principal cash by then), spuriously diverting
        // the junior classes' last coupon to equity's benefit (#67).
        var numerator = CoverageNumerator(deal, dynGroup, periodCf);

        // IC ratios up-front: numerator is the period collateral interest collected
        // (net of fees/expenses paid senior to the notes — the funds entering this
        // step), denominator the level set's interest due this period.
        var interestCollected = availableInterest;
        var icRatioPct = new double?[cascade.Count];
        for (var i = 0; i < cascade.Count; i++)
        {
            if (!cascade[i].IcTriggerPct.HasValue)
                continue;
            // Deferred interest is principal balance: the test's interest due excludes it (it includes
            // the interest accruing on it, which the class's coupon already does).
            var due = levelClasses[i].Sum(c => c.InterestDue(cfDate, rateProvider, allTranches)
                                               - (c.DeferrablePriorityClasses != null ? c.DeferredInterest : 0));
            icRatioPct[i] = due > 0.005 ? interestCollected / due * 100.0 : double.PositiveInfinity;
        }

        // Cure diversions pay the full note stack sequentially, senior-first — the
        // most junior level's (cumulative) class list is that stack in order.
        var noteStack = new SequentialStructure(levelClasses[^1].Cast<IPayable>().ToList());

        var paidClasses = new HashSet<DynamicClass>();
        var totalDiverted = 0.0;

        for (var i = 0; i < cascade.Count; i++)
        {
            var level = cascade[i];

            // 1) This level's interest: the classes not already paid at a senior
            // level. Pass all remaining funds — a coupon class takes only its due
            // (DynamicClass.PayInterest), and with no funds it books the unpaid
            // coupon as a shortfall (#58 parity with SequentialStructure).
            foreach (var cls in levelClasses[i])
            {
                if (!paidClasses.Add(cls) || cls.IsLockedOut(cfDate))
                    continue;
                var funds = availableInterest < 0.01 ? 0 : availableInterest;
                availableInterest -= cls.PayInterest(null, cfDate, funds, rateProvider, allTranches);
            }

            // 2) Test coverage at this level (current balances — senior levels'
            // diversions this period have already paid the stack down).
            var denom = levelClasses[i].Sum(c => c.Balance);
            var ocRatioPct = denom > 0.005 ? numerator / denom * 100.0 : double.PositiveInfinity;
            var ocFail = level.OcTriggerPct.HasValue && ocRatioPct < level.OcTriggerPct.Value;
            var icFail = level.IcTriggerPct.HasValue && icRatioPct[i] < level.IcTriggerPct.Value;

            if (level.OcTriggerPct.HasValue)
                dynGroup.AddTriggerResult(cfDate, $"OC_{level.Level}",
                    ocRatioPct, level.OcTriggerPct.Value, !ocFail);
            if (level.IcTriggerPct.HasValue)
                dynGroup.AddTriggerResult(cfDate, $"IC_{level.Level}",
                    icRatioPct[i]!.Value, level.IcTriggerPct.Value, !icFail);

            if (!ocFail && !icFail)
                continue;

            // 3) Cure: an OC failure needs exactly the paydown that restores
            // OC(L) to its trigger; an IC-only failure sweeps the remaining
            // interest (reference-model parity — IC cures by deleveraging, so all
            // available interest turns to principal until the test passes).
            var need = ocFail
                ? Math.Max(0.0, denom - numerator / (level.OcTriggerPct!.Value / 100.0))
                : availableInterest;
            var cure = Math.Min(Math.Max(availableInterest, 0.0), need);
            if (cure <= 0.005)
                continue;

            var diverted = Spend(noteStack.PaySp(null, cfDate, cure, () => { }));
            availableInterest -= diverted;
            totalDiverted += diverted;
        }

        dynGroup.SetVariable("coverage_diverted", totalDiverted);

        // 4) Remaining interest continues down the normal interest structure — the
        // classes below the cascade (junior/sub interest, residual sweep), in
        // structure order, skipping the cascade classes already paid above.
        if (dynGroup.InterestPayable != null)
            availableInterest = PayInterestSkippingPaid(dynGroup.InterestPayable, paidClasses,
                cfDate, availableInterest, rateProvider, allTranches);

        return Math.Max(availableInterest, 0.0);
    }

    /// <summary>
    ///     Pays interest through <paramref name="payable" /> while skipping classes
    ///     the coverage cascade already paid. A container none of whose leaf
    ///     classes was cascade-paid pays natively — preserving its own semantics
    ///     (e.g. PRORATA scaling on a shortfall); a container holding cascade
    ///     classes is descended in order so only the unpaid remainder pays.
    /// </summary>
    private static double PayInterestSkippingPaid(IPayable payable, HashSet<DynamicClass> paidClasses,
        DateTime cfDate, double availableInterest, IRateProvider rateProvider,
        List<DynamicTranche> allTranches)
    {
        if (payable is DynamicClass cls)
        {
            if (paidClasses.Contains(cls) || cls.IsLockedOut(cfDate))
                return availableInterest;
            var funds = availableInterest < 0.01 ? 0 : availableInterest;
            return availableInterest - cls.PayInterest(null, cfDate, funds, rateProvider, allTranches);
        }

        if (!payable.Leafs().OfType<DynamicClass>().Any(paidClasses.Contains))
        {
            var funds = availableInterest < 0.01 ? 0 : availableInterest;
            return availableInterest - payable.PayInterest(null, cfDate, funds, rateProvider, allTranches);
        }

        foreach (var child in payable.GetChildren() ?? new List<IPayable>())
            availableInterest = PayInterestSkippingPaid(child, paidClasses, cfDate,
                availableInterest, rateProvider, allTranches);
        return availableInterest;
    }

    /// <summary>
    ///     True when the deal defines <paramref name="varName" /> as a deal
    ///     variable or scheduled variable — mirroring the lookup order (and
    ///     casing rules) of <see cref="DynamicGroup.GetVariableObj" />, which
    ///     otherwise silently returns 0 for a missing variable.
    /// </summary>
    private static bool DealCarriesVariable(IDeal deal, string varName)
    {
        return deal.DealVariables.Any(v =>
                   v.VariableName.Equals(varName, StringComparison.InvariantCultureIgnoreCase)) ||
               ScheduledVariableIndex.Contains(deal, varName);
    }

    /// <summary>
    /// Pay INTEREST and PRINCIPAL steps interleaved by seniority level.
    /// Walks the top-level children of each payable structure in lockstep.
    /// </summary>
    private (double interest, double sched, double prepay, double recov) PayInterleavedSteps(
        IDeal deal, DynamicGroup dynGroup, IRateProvider rateProvider,
        PeriodCashflows adjPeriodCf, CashflowAllocs cfAlloc,
        List<TriggerValue> triggerValues, IPayRuleExecutor payRuleExecutor,
        List<DynamicTranche> allTranches, WfOrder order,
        double availableInterest, double availableSchedPrin,
        double availablePrepayPrin, double availableRecovPrin)
    {
        var intChildren = dynGroup.InterestPayable?.GetChildren() ?? new List<IPayable>();
        var schedChildren = dynGroup.ScheduledPayable?.GetChildren() ?? new List<IPayable>();
        var prepayChildren = dynGroup.PrepayPayable?.GetChildren() ?? new List<IPayable>();
        var recovChildren = dynGroup.RecoveryPayable?.GetChildren() ?? new List<IPayable>();

        var maxChildren = new[] { intChildren.Count, schedChildren.Count, prepayChildren.Count, recovChildren.Count }.Max();

        for (var i = 0; i < maxChildren; i++)
        {
            if (order == WfOrder.InterestFirst)
            {
                availableInterest = PayInterestChild(dynGroup, rateProvider, adjPeriodCf, allTranches,
                    intChildren, i, availableInterest);
                (availableSchedPrin, availablePrepayPrin, availableRecovPrin) =
                    PayPrincipalChildren(deal, dynGroup, adjPeriodCf, triggerValues, payRuleExecutor,
                        schedChildren, prepayChildren, recovChildren, i,
                        availableSchedPrin, availablePrepayPrin, availableRecovPrin);
            }
            else // PrincipalFirst
            {
                (availableSchedPrin, availablePrepayPrin, availableRecovPrin) =
                    PayPrincipalChildren(deal, dynGroup, adjPeriodCf, triggerValues, payRuleExecutor,
                        schedChildren, prepayChildren, recovChildren, i,
                        availableSchedPrin, availablePrepayPrin, availableRecovPrin);
                availableInterest = PayInterestChild(dynGroup, rateProvider, adjPeriodCf, allTranches,
                    intChildren, i, availableInterest);
            }
        }

        CoverNoteExcessFromReserve(dynGroup, adjPeriodCf);

        return (availableInterest, availableSchedPrin, availablePrepayPrin, availableRecovPrin);
    }

    /// <summary>
    /// Pay interest for a single seniority level (one child of InterestPayable).
    /// </summary>
    private double PayInterestChild(DynamicGroup dynGroup, IRateProvider rateProvider,
        PeriodCashflows periodCf, List<DynamicTranche> allTranches,
        List<IPayable> intChildren, int index, double availableInterest)
    {
        if (index >= intChildren.Count)
            return availableInterest;

        var child = intChildren[index];

        // Out of funds at this seniority level. Walk the child anyway so its classes
        // book their unpaid coupon as a shortfall (#58) — but take no reserve draw,
        // which leaves the cash outcome exactly as it was when the level was skipped.
        if (availableInterest < 0.01)
        {
            child.PayInterest(null, periodCf.CashflowDate, 0, rateProvider, allTranches);
            return availableInterest;
        }

        var due = child.InterestDue(periodCf.CashflowDate, rateProvider, allTranches);
        var paidFromAvailable = Math.Min(availableInterest, due);
        var paidFromReserve = DrawFromReserve(dynGroup, due - paidFromAvailable);
        // Pass all available interest (plus reserve top-up) so a ResidualInterest
        // child sweeps the remainder; coupon classes take only their due, so the
        // excess flows back unchanged when there's no sweeper. Mirrors
        // PayInterestStep (Payscen TrancheAllocator parity).
        var paid = child.PayInterest(null, periodCf.CashflowDate,
            availableInterest + paidFromReserve, rateProvider, allTranches);

        var paidFromPool = Math.Max(0, paid - paidFromReserve);
        return availableInterest - paidFromPool;
    }

    /// <summary>
    /// Pay scheduled, unscheduled, and recovery principal for a single seniority level.
    /// </summary>
    private (double sched, double prepay, double recov) PayPrincipalChildren(
        IDeal deal, DynamicGroup dynGroup, PeriodCashflows adjPeriodCf,
        List<TriggerValue> triggerValues, IPayRuleExecutor payRuleExecutor,
        List<IPayable> schedChildren, List<IPayable> prepayChildren, List<IPayable> recovChildren,
        int index, double availableSchedPrin, double availablePrepayPrin, double availableRecovPrin)
    {
        if (index < schedChildren.Count && availableSchedPrin > 0.01)
        {
            var child = schedChildren[index];
            availableSchedPrin -= Spend(child.PaySp(null, adjPeriodCf.CashflowDate, availableSchedPrin,
                () => ExecutePayRules(deal, dynGroup, payRuleExecutor, triggerValues, adjPeriodCf)));
        }

        if (index < prepayChildren.Count && availablePrepayPrin > 0.01)
        {
            var child = prepayChildren[index];
            availablePrepayPrin -= Spend(child.PayUsp(null, adjPeriodCf.CashflowDate, availablePrepayPrin,
                () => ExecutePayRules(deal, dynGroup, payRuleExecutor, triggerValues, adjPeriodCf)));
        }

        if (index < recovChildren.Count && availableRecovPrin > 0.01)
        {
            var child = recovChildren[index];
            availableRecovPrin -= Spend(child.PayRp(null, adjPeriodCf.CashflowDate, availableRecovPrin,
                () => ExecutePayRules(deal, dynGroup, payRuleExecutor, triggerValues, adjPeriodCf)));
        }

        return (availableSchedPrin, availablePrepayPrin, availableRecovPrin);
    }

    /// <summary>
    /// Cover note balance exceeding pool balance by drawing from reserve.
    /// Per prospectus: reserve can cover "principal payments needed to prevent
    /// aggregate principal amount of notes from exceeding Pool Balance"
    /// </summary>
    private void CoverNoteExcessFromReserve(DynamicGroup dynGroup, PeriodCashflows periodCf)
    {
        var poolBalance = dynGroup.GetVariable("collat_balance");
        var noteBalance = dynGroup.Balance();

        if (noteBalance <= poolBalance)
            return;

        var excess = noteBalance - poolBalance;
        var reserveDraw = DrawFromReserve(dynGroup, excess);

        if (reserveDraw > 0 && dynGroup.ScheduledPayable != null)
        {
            // Pay down notes with reserve funds (sequential). What the structure's classes could
            // not take goes back to the reserve: it was drawn for the notes and reached none, so
            // the draw is undone by that much (not booked as a deposit).
            var paid = Spend(dynGroup.ScheduledPayable.PaySp(null, periodCf.CashflowDate, reserveDraw, () => { }));
            if (reserveDraw - paid > 0.005)
                dynGroup.FundsAccount!.Return(reserveDraw - paid);
        }
    }

    /// <summary>
    ///     Pay scheduled principal via ScheduledPayable.
    ///     Returns the remaining unallocated scheduled principal.
    /// </summary>
    private double PayScheduledPrincipalStep(IDeal deal, DynamicGroup dynGroup, PeriodCashflows adjPeriodCf,
        CashflowAllocs cfAlloc, List<TriggerValue> triggerValues, IPayRuleExecutor payRuleExecutor,
        double availableSchedPrin)
    {
        if (dynGroup.ScheduledPayable == null || availableSchedPrin < 0.01)
            return availableSchedPrin;

        dynGroup.CurrentPeriodCashflows = adjPeriodCf;
        var paid = Spend(dynGroup.ScheduledPayable.PaySp(null, adjPeriodCf.CashflowDate, availableSchedPrin,
            () => ExecutePayRules(deal, dynGroup, payRuleExecutor, triggerValues, adjPeriodCf)));

        // After scheduled principal, check if reserve draw needed for note > pool
        CoverNoteExcessFromReserve(dynGroup, adjPeriodCf);

        return availableSchedPrin - paid;
    }

    /// <summary>
    ///     Pay unscheduled (prepay) principal via PrepayPayable.
    ///     Returns the remaining unallocated prepay principal.
    /// </summary>
    private double PayUnscheduledPrincipalStep(IDeal deal, DynamicGroup dynGroup, PeriodCashflows adjPeriodCf,
        CashflowAllocs cfAlloc, List<TriggerValue> triggerValues, IPayRuleExecutor payRuleExecutor,
         double availablePrepayPrin)
    {
        if (dynGroup.PrepayPayable == null || availablePrepayPrin < 0.01)
            return availablePrepayPrin;

        dynGroup.CurrentPeriodCashflows = adjPeriodCf;
        var paid = Spend(dynGroup.PrepayPayable.PayUsp(null, adjPeriodCf.CashflowDate, availablePrepayPrin,
            () => ExecutePayRules(deal, dynGroup, payRuleExecutor, triggerValues, adjPeriodCf)));

        // After unscheduled principal, check if reserve draw needed for note > pool
        CoverNoteExcessFromReserve(dynGroup, adjPeriodCf);

        return availablePrepayPrin - paid;
    }

    /// <summary>
    ///     Pay recovery principal via RecoveryPayable.
    ///     Returns the remaining unallocated recovery principal.
    /// </summary>
    private double PayRecoveryPrincipalStep(IDeal deal, DynamicGroup dynGroup, PeriodCashflows adjPeriodCf,
        CashflowAllocs cfAlloc, List<TriggerValue> triggerValues, IPayRuleExecutor payRuleExecutor,
        double availableRecovPrin)
    {
        if (dynGroup.RecoveryPayable == null || availableRecovPrin < 0.01)
            return availableRecovPrin;

        dynGroup.CurrentPeriodCashflows = adjPeriodCf;
        var paid = Spend(dynGroup.RecoveryPayable.PayRp(null, adjPeriodCf.CashflowDate, availableRecovPrin,
            () => ExecutePayRules(deal, dynGroup, payRuleExecutor, triggerValues, adjPeriodCf)));

        // After recovery principal, check if reserve draw needed for note > pool
        CoverNoteExcessFromReserve(dynGroup, adjPeriodCf);

        return availableRecovPrin - paid;
    }

    private static bool ExcessSpreadFirstLoss(IDeal deal, List<string> executionOrder)
    {
        return deal.OcTargetConfig == null &&
            !executionOrder.Any(s =>
            {
                var u = s.ToUpperInvariant();
                return u == "EXCESS_TURBO" || u == "EXCESS" || u == "EXCESS_RELEASE";
            });
    }

    /// <summary>
    ///     Allocate the period's Modification Loss Amount down the deal's Modification Loss
    ///     Priority.
    ///
    ///     WHY THIS IS NOT THE WRITEDOWN STEP. Agency CRT states a modification ladder that is
    ///     not the Tranche Write-down Priority. STACR 2025-DNA1 ("Allocation of Modification Loss
    ///     Amount", printed p.83-84) lists THIRTEEN priorities, and above the first-loss class
    ///     every level takes an Interest Accrual Amount bite before a Class Notional one:
    ///
    ///         first   B-3H  -> Preliminary Class Notional Amount
    ///         second  B-2H  -> Interest Accrual Amount
    ///         third   B-2H  -> Preliminary Class Notional Amount
    ///         fourth  B-1H  -> Interest Accrual Amount
    ///         fifth   B-1H  -> Preliminary Class Notional Amount
    ///         sixth   M-2B/M-2BH pro rata -> the M-2B NOTES Interest Accrual Amount
    ///         ...     through thirteenth
    ///
    ///     A single amount walking a single structure, capped at each rung's balance, expresses
    ///     the first priority and none of the rest — the boundary graam-harmony #4777 shipped at
    ///     and #4794 removes.
    ///
    ///     WHY IT RUNS BEFORE INTEREST. The interest bites reduce the Interest Payment Amount for
    ///     THIS Payment Date, so they have to be booked before the interest sweep reads what each
    ///     class is due. That placement is safe for the notional bites too: a class accrues on
    ///     `TrancheCashflow.BeginBalance`, which is stamped from the balance as it stands the
    ///     first time the period touches the class — so a notional bite taken here does not
    ///     shrink the same period's accrual, which is what the document wants ("the Class
    ///     Notional Amount ... immediately prior to such Payment Date").
    ///
    ///     WHY IT ANTICIPATES THE WRITEDOWN. The document computes the Preliminary Tranche
    ///     Write-down Amount BEFORE allocating the Modification Loss Amount, and the Preliminary
    ///     Class Notional Amount each notional rung is capped at is net of it. This step runs
    ///     before the WRITEDOWN step, so it subtracts that period's write-down from the notional
    ///     rungs' capacity in ladder order rather than observing a reduction that has not
    ///     happened yet. Credit events get first claim on the junior notional; the modification
    ///     takes what is left.
    /// </summary>
    private void PayModificationLossStep(IDeal deal, DynamicGroup dynGroup, IRateProvider rateProvider,
        PeriodCashflows periodCf, IEnumerable<DynamicTranche> allTranches, bool excessSpreadFirstLoss)
    {
        var planned = dynGroup.PendingModificationWritedown;
        var notionalTaken = AllocateModificationLoss(deal, dynGroup, rateProvider, periodCf, allTranches,
            excessSpreadFirstLoss, apply: true);

        // The tests already counted `planned`. If the walk landed somewhere else, they read a
        // Principal Loss Amount the deal never had — refuse rather than leave the two
        // disagreeing. Only when a plan was made: the first period has no ladder to plan from.
        if (dynGroup.ModificationWritedownPlanned && Math.Abs(notionalTaken - planned) > 0.01)
            throw new DealModelingException(deal.DealName,
                $"The Modification Loss Priority wrote {notionalTaken:N2} off the notional priorities " +
                $"on {periodCf.CashflowDate:yyyy-MM-dd}, but the loss tests were run on {planned:N2}. " +
                "Something between the tests and the MODIFICATION_LOSS step changed the ladder or the " +
                "balances it reads, so the tests saw a different Principal Loss Amount than the deal booked.");

        // The loss tests count these (`cum_mod_writedown`); see DynamicGroup.CumModificationWritedown.
        dynGroup.CumModificationWritedown += notionalTaken;
        dynGroup.PendingModificationWritedown = 0;
        dynGroup.ModificationWritedownPlanned = false;
    }

    /// <summary>
    ///     What this period's MODIFICATION_LOSS step will write off the notional priorities,
    ///     computed BEFORE the period's triggers are tested, so a loss test reads this Payment
    ///     Date's Principal Loss Amount and not the last one's.
    ///
    ///     Triggers are tested before the pay rules run and before any step, so the step's own
    ///     total arrives a period late. The allocation is decided entirely by state that is
    ///     already fixed when the period opens — balances "immediately prior to such Payment
    ///     Date", this period's accruals, the posted Modification Loss Amount and the credit-event
    ///     write-down it reserves for — so a dry run of the same walk gives the same number the
    ///     step applies. One walk with an `apply` flag rather than two copies, so they cannot
    ///     drift apart.
    ///
    ///     Reads the ladder the pay rules declared in the PRIOR period. In the first period no
    ///     rule has run yet, so there is no ladder to walk and this returns 0: the first Payment
    ///     Date's test counts no modification loss.
    /// </summary>
    private double PlanModificationWritedown(IDeal deal, DynamicGroup dynGroup, IRateProvider rateProvider,
        PeriodCashflows periodCf, IEnumerable<DynamicTranche> allTranches, bool excessSpreadFirstLoss)
    {
        var ladder = dynGroup.ModificationLossLadder;
        dynGroup.ModificationWritedownPlanned = ladder != null && ladder.Rungs.Count > 0;
        return AllocateModificationLoss(deal, dynGroup, rateProvider, periodCf, allTranches,
            excessSpreadFirstLoss, apply: false);
    }

    /// <returns>The amount written off the ladder's NOTIONAL priorities (applied or, with
    ///     <paramref name="apply" /> false, the amount that would be).</returns>
    private double AllocateModificationLoss(IDeal deal, DynamicGroup dynGroup, IRateProvider rateProvider,
        PeriodCashflows periodCf, IEnumerable<DynamicTranche> allTranches, bool excessSpreadFirstLoss,
        bool apply)
    {
        var ladder = dynGroup.ModificationLossLadder;
        if (ladder == null || ladder.Rungs.Count == 0)
            return 0;

        var amount = ModificationLossAmt(deal, dynGroup, periodCf);
        if (amount < -0.005)
            // A negative net is a Modification GAIN Amount, which runs its OWN seven-priority
            // ladder in the reverse direction (reimbursing unreimbursed interest reductions to
            // the offered classes first). That is not modelled, and this step must not quietly
            // discard the caller's number as though it were zero — netting it away turns a
            // reimbursement into a loss the deal keeps.
            throw new DealModelingException(deal.DealName,
                $"A negative Modification Loss Amount ({amount:N2}) was posted for " +
                $"{periodCf.CashflowDate:yyyy-MM-dd}. A net Modification Excess is a Modification " +
                "Gain Amount and is allocated down a different priority list, which this engine " +
                "does not model. Post gains on their own channel when it does, not as a negative " +
                "loss.");

        if (amount <= 0.005)
            return 0;

        var cfDate = periodCf.CashflowDate;
        var allTranchesList = allTranches?.ToList();

        // What this period's credit events will take off the notional rungs, consumed in ladder
        // order. The write-down ladder and the modification ladder's notional rungs run the same
        // classes in the same reverse-seniority order, so walking it here reproduces where the
        // write-down will land without applying it.
        // What this period's credit events will take off the notional rungs. GROSS, which is
        // right only while nothing absorbs a slice of it before the funded classes see it.
        // `PayWritedownStep` routes the loss through `AbsorbLossFromExcessSpread` first whenever
        // an ExcessInterest strip exists, and `WritedownCapacity` returns 0 for that strip — so
        // the reservation walk cannot see it, over-reserves junior notional, and pushes the
        // modification one or more priorities more senior than the document's Preliminary Class
        // Notional Amount cap allows. Agency CRT has no such strip; refuse the combination
        // rather than model it wrong.
        // Gated on the SAME flag that decides whether the absorption actually runs. Refusing on
        // the mere presence of the strip rejected deals where `AbsorbLossFromExcessSpread` is
        // never invoked (one declaring an OC target, or any EXCESS step) and the reservation walk
        // is exact — a new hard failure on a legitimate path.
        if (excessSpreadFirstLoss && dynGroup.DynamicClasses.Any(dc => dc.IsExcessInterest))
            throw new DealModelingException(deal.DealName,
                "This deal declares both a Modification Loss Priority and an excess-spread " +
                "(ExcessInterest) class. Excess spread absorbs a credit-event loss before the " +
                "funded classes see it, and the modification step reserves each notional " +
                "priority's capacity against the GROSS write-down, so the two together would " +
                "allocate the Modification Loss Amount too far up the stack. Not modelled.");

        // Reserved PER CLASS by walking the deal's OWN write-down ladder in ITS order, rather
        // than assuming that order matches the modification ladder's notional rungs. It does on
        // agency CRT, but nothing enforced it, and a deal whose write-down structure orders
        // classes differently silently docked the wrong rung and landed the modification on the
        // wrong class.
        var reserved = ReserveCreditEventWritedown(dynGroup,
            Math.Max(WritedownAmt(deal, dynGroup, periodCf), 0), cfDate);

        var remaining = amount;
        var notionalTaken = 0.0;

        foreach (var rung in ladder.Rungs)
        {
            if (remaining <= 0.005)
                break;

            var capacity = ModificationLossLadder.RungCapacity(rung, cfDate, rateProvider, allTranchesList);

            if (rung.Effect == ModificationLossEffect.Notional)
                // Only NOTIONAL rungs are docked: an interest bite erodes no notional, so a
                // write-down cannot compete with it for capacity.
                foreach (var leaf in rung.Target.Leafs().OfType<DynamicClass>())
                    if (reserved.TryGetValue(leaf, out var taken))
                    {
                        capacity -= taken;
                        reserved[leaf] = 0;
                    }

            if (capacity <= 0.005)
                continue;

            var take = Math.Min(remaining, capacity);

            if (rung.Effect == ModificationLossEffect.Interest)
            {
                if (apply)
                    ApplyModificationInterest(rung, cfDate, take, rateProvider, allTranchesList);
            }
            else if (!apply)
            {
                // What the rung would absorb: `take`, by the same argument the applied branch
                // makes below (the rung's capacity and the cascade's own cap are one quantity).
                notionalTaken += take;
            }
            else
            {
                // Accumulate what was APPLIED, not what was offered. They diverge whenever a
                // class absorbs less than the rung's capacity suggested, and the transfer must
                // mirror the actual reduction or the two halves stop summing to zero.
                // What was APPLIED, which is what the transfer must mirror. It also equals what
                // was offered, and provably so rather than by luck: the rung's capacity and the
                // cascade's own cap are the SAME quantity (`WritedownCapacity`, zero for an
                // excess-spread strip or a residual), and `SequentialStructure` re-runs its
                // residual pass with lockout ignored, so a locked-out class still absorbs.
                // `remaining` is therefore charged `take` below — an extra "charge the applied
                // amount" line looked like a safeguard and was unreachable, which is the same
                // dead-code-as-fix shape the reservation walk had.
                notionalTaken += ApplyModificationNotional(rung, cfDate, take);
            }

            remaining -= take;
        }

        // The receiving half of the transfer, booked ONCE against the summed notional bites
        // rather than per rung — the document adds "the sum of amounts included in the first,
        // third, fifth, eighth, ninth, eleventh and thirteenth priorities" to the senior
        // reference tranche's Class Notional Amount.
        if (apply && notionalTaken > 0.005 && ladder.WriteUpClass != null)
            ladder.WriteUpClass.IncreaseNotional(cfDate, notionalTaken);

        return notionalTaken;
    }

    /// <summary>
    ///     How much of this period's credit-event write-down each class will absorb, by walking
    ///     the deal's own WRITEDOWN structure in its own order and filling each leaf to its
    ///     capacity. The document computes the Preliminary Tranche Write-down Amount before
    ///     allocating the Modification Loss Amount, and the Preliminary Class Notional Amount
    ///     each notional rung caps at is net of it — so the modification has to anticipate a
    ///     reduction that has not been applied yet. Pure: reads balances, mutates nothing.
    /// </summary>
    private static Dictionary<DynamicClass, double> ReserveCreditEventWritedown(DynamicGroup dynGroup,
        double writedownAmt, DateTime cfDate)
    {
        var reserved = new Dictionary<DynamicClass, double>();
        if (writedownAmt <= 0 || dynGroup.WritedownPayable == null)
            return reserved;

        var remaining = writedownAmt;
        var seen = new HashSet<DynamicClass>();
        foreach (var leaf in OrderedLeaves(dynGroup.WritedownPayable).OfType<DynamicClass>())
        {
            if (remaining <= 0)
                break;
            // DEDUPED, because `OrderedLeaves` walks the declared tree and a class can appear in
            // more than one leg (overlapping SEQ/PRORATA legs are expected here — CSCAP subtracts
            // one set from the other). `IPayable.Leafs()` returns a HashSet and dedupes; this
            // walk did not, so a repeated class had its capacity counted twice against the
            // write-down AND had its earlier reservation overwritten by `reserved[leaf] = taken`.
            if (!seen.Add(leaf))
                continue;
            var capacity = Math.Max(leaf.WritedownCapacity(cfDate), 0);
            if (capacity <= 0)
                continue;
            // Assigned, not accumulated: `seen` already guarantees one visit per class, so a
            // `TryGetValue`-and-add here would be a branch that can never be taken — dead code
            // that reads as a second safeguard. One or the other, and the dedupe is the correct
            // half: this walk is PURE, so a repeated leaf re-reads its full WritedownCapacity
            // and counting it twice consumes write-down that does not exist.
            reserved[leaf] = Math.Min(remaining, capacity);
            remaining -= reserved[leaf];
        }

        return reserved;
    }

    /// <summary>
    ///     A payable's leaves in DECLARED order. `IPayable.Leafs()` returns a HashSet, whose
    ///     iteration order is not the structure's — and the whole point here is the order.
    /// </summary>
    private static IEnumerable<IPayable> OrderedLeaves(IPayable payable)
    {
        if (payable == null)
            yield break;
        if (payable.IsLeaf)
        {
            yield return payable;
            yield break;
        }

        foreach (var child in payable.GetChildren() ?? new List<IPayable>())
        foreach (var leaf in OrderedLeaves(child))
            yield return leaf;
    }

    /// <summary>
    ///     Book an interest rung: split across the rung's classes by Class Notional Amount and
    ///     reduce each one's Interest Accrual Amount. No notional moves, so credit enhancement is
    ///     untouched — which is the whole economic difference between the two rung kinds.
    /// </summary>
    private static void ApplyModificationInterest(ModificationLossRung rung, DateTime cfDate,
        double amount, IRateProvider rateProvider, IEnumerable<DynamicTranche> allTranches)
    {
        var leaves = rung.Target.Leafs().OfType<DynamicClass>().ToList();
        var weights = leaves.Select(l => rung.SharedByAccrual
            ? Math.Max(l.ModificationInterestAccrual(cfDate, rateProvider, allTranches), 0)
            : l.CurrentBalance(cfDate)).ToList();
        var total = weights.Sum();
        if (total <= 0)
            return;

        // ACROSS classes, pro rata on Class Notional Amount — the document says so ("pro rata
        // based on their Class Notional Amounts immediately prior to such Payment Date"), unless
        // the rung is one its document shares by Interest Accrual Amount.
        // WITHIN a class, the split is by Interest Accrual Amount, which is a different basis
        // and also the document's ("allocated to reduce the Interest Payment Amounts ... pro
        // rata, based on their Interest Accrual Amounts"). The two coincide only when the
        // tranches share a coupon, which is exactly what a MACR combination does not do.
        for (var i = 0; i < leaves.Count; i++)
            leaves[i].BookModificationInterestLoss(cfDate, amount * weights[i] / total, rateProvider,
                allTranches);
    }

    /// <summary>
    ///     Book a notional rung through the rung's own payable, so a PRORATA pair splits by the
    ///     engine's own rule rather than a second implementation of it, then stamp the portion
    ///     each class absorbed as a MODIFICATION writedown so a reader can tell it apart from a
    ///     credit-event one on the same row.
    /// </summary>
    /// <returns>What the rung's classes actually absorbed, which is not always what was offered.</returns>
    private static double ApplyModificationNotional(ModificationLossRung rung, DateTime cfDate,
        double amount)
    {
        var leaves = rung.Target.Leafs().OfType<DynamicClass>().ToList();

        // Stamp the CLASS and its TRANCHES, which are separate cashflow rows: DynamicClass.Writedown
        // books the class row and then splits the same amount across the tranche rows, and the
        // waterfall response serializes the TRANCHE rows. Stamping only the class left every
        // reported ModificationWritedown at zero while the writedown itself was plainly there.
        // DynamicTranche derives from DynamicClass, so one list covers both levels.
        var stampable = leaves
            .Concat(leaves.SelectMany(l => (IEnumerable<DynamicClass>?)l.DynamicTranches
                                           ?? Array.Empty<DynamicClass>()))
            .Distinct()
            .ToList();

        // Measured by BALANCE, not by CumWritedown. `DynamicClass.Writedown` reduces the balance
        // unconditionally but only advances CumWritedown `if (RecievesPrincipal())` — so for a
        // class that does not receive principal the notional fell while the delta read zero,
        // which reported ModificationWritedown as 0, skipped the pseudo-class propagation and
        // left an attached IO strip on an un-reduced notional. Balance is what the rung actually
        // moved, on every class shape.
        var before = stampable.ToDictionary(c => c, c => c.CurrentBalance(cfDate));

        rung.Target.PayWritedown(null, cfDate, amount, () => { });

        foreach (var node in stampable)
        {
            var applied = before[node] - node.CurrentBalance(cfDate);
            if (applied <= 0)
                continue;
            node.GetCashflow(cfDate).ModificationWritedown += applied;
        }

        // Pseudo-classes (IO strips) hang off the CLASS notional, so they follow the class-level
        // amount once — not once per tranche.
        var classTotal = 0.0;
        foreach (var leaf in leaves)
        {
            var applied = before[leaf] - leaf.CurrentBalance(cfDate);
            if (applied <= 0)
                continue;
            classTotal += applied;
            WritedownPseudoClassStatic(leaf, cfDate, applied);
        }

        return classTotal;
    }

    /// <summary>
    ///     IO strips and other pseudo-classes hang off a class's notional, so they have to follow
    ///     a modification notional bite exactly as they follow a credit-event writedown.
    /// </summary>
    private static void WritedownPseudoClassStatic(DynamicClass dynClass, DateTime cashflowDate, double writedownAmt)
    {
        foreach (var pseudoClass in dynClass.DynamicGroup.ApplicablePseudoClasses(dynClass))
            pseudoClass.Writedown(cashflowDate, writedownAmt);
    }

    /// <summary>
    ///     Pay writedowns via WritedownPayable.
    /// </summary>
    private void PayWritedownStep(DynamicGroup dynGroup, PeriodCashflows periodCf, double writedownAmt,
        bool excessSpreadFirstLoss)
    {
        if (writedownAmt <= 0 || dynGroup.WritedownPayable == null)
            return;

        // Excess-spread first-loss: an ExcessInterest (XS / monthly-excess-cashflow) strip
        // absorbs the period loss out of the excess spread it swept this period, BEFORE any
        // funded bond is written down. XS has no principal (its notional balance is reset to
        // the pool each period), so it can only absorb via excess spread; only the shortfall
        // (loss beyond this period's excess spread) cascades to the funded bonds below.
        // Driven by the ExcessInterest TYPE — no writedown-structure placement required — and
        // gated by excessSpreadFirstLoss so OC/turbo deals defer to that path.
        if (excessSpreadFirstLoss)
        {
            // Absorbing a loss out of excess spread is not a write-off of the loss — it is the
            // excess-spread strip funding the recovery on the bonds' behalf ("XS increases
            // recoveries"). The absorbed cash must therefore pay down bond principal, so the
            // liability side declines with the collateral. Without this, the collateral shrinks
            // by the full defaulted principal while the notes only shrink by (recovery + the
            // shortfall write-down), leaving the notes permanently over the pool and unable to
            // pay off or write down at maturity. Route it through the recovery waterfall so it
            // amortizes the notes sequentially, building credit support beneath the juniors.
            //
            // The strip gives up what the notes took, and no more. The payment is made first and
            // the strip then funds what was paid. Taken off the strip first, excess that no note
            // could take (the notes have retired, or there is no recovery structure) left the
            // strip and reached no one.
            var offered = Math.Min(writedownAmt, ExcessSpreadSwept(dynGroup, periodCf));
            var principalPayable = dynGroup.RecoveryPayable ?? dynGroup.PrepayPayable;
            var paid = offered > 0.005 && principalPayable != null
                ? Spend(principalPayable.PayRp(null, periodCf.CashflowDate, offered, () => { }))
                : 0.0;
            if (paid > 0.005)
            {
                AbsorbLossFromExcessSpread(dynGroup, periodCf, paid);
                writedownAmt -= paid;
            }

            if (writedownAmt <= 0.005)
                return;
        }

        // Track cumWritedowns before to determine what was applied to each class
        var leaves = dynGroup.WritedownPayable.Leafs();
        var beforeWritedowns = leaves.OfType<DynamicClass>()
            .ToDictionary(dc => dc, dc => dc.CumWritedown);

        // Use PayWritedown which properly handles SEQ/PRORATA/nested structures
        dynGroup.WritedownPayable.PayWritedown(null, periodCf.CashflowDate, writedownAmt, () => { });

        // Handle pseudo-classes (IO strips, etc.) for any class that had writedowns applied
        foreach (var leaf in leaves.OfType<DynamicClass>())
        {
            var writedownApplied = leaf.CumWritedown - beforeWritedowns[leaf];
            if (writedownApplied > 0)
                WritedownPseudoClass(leaf, periodCf.CashflowDate, writedownApplied);
        }
    }

    /// <summary>
    ///     Called before a write-down sized as what the notes stand over the pool by. A certificate
    ///     is the overcollateralization, the pool less the notes, so with the notes over the pool
    ///     it holds nothing, whatever balance it carried into the period. Left at that balance and
    ///     named in the write-down structure, it took part of the write-down, and the notes ended
    ///     the period over the pool by what it took.
    /// </summary>
    private static void ZeroCertificatesUnderNotesOverPool(DynamicGroup dynGroup)
    {
        foreach (var certificate in dynGroup.DynamicClasses.Where(dc =>
                     dc.Tranche.TrancheTypeEnum == TrancheTypeEnum.Certificate))
            certificate.SetBalance(0);
    }

    /// <summary>
    ///     WRITEDOWN sized overPool: writes down what the funded classes stand above the pool by.
    ///     A write-down taken by a class that is not a note (an IO class heading the write-down
    ///     order) leaves the notes above the pool, so the same loss would be measured again next
    ///     period: the run stops instead.
    /// </summary>
    private void PayOverPoolWritedown(IDeal deal, DynamicGroup dynGroup, PeriodCashflows periodCf,
        bool excessSpreadFirstLoss)
    {
        var notNotes = (dynGroup.WritedownPayable?.Leafs().OfType<DynamicClass>() ?? Enumerable.Empty<DynamicClass>())
            .Where(dc => dynGroup.DealClasses?.Contains(dc) != true)
            .Select(dc => (Class: dc, Before: dc.CumWritedown)).ToList();

        var overPool = NotesOverPool(dynGroup, periodCf);
        if (overPool > 0)
            ZeroCertificatesUnderNotesOverPool(dynGroup);
        PayWritedownStep(dynGroup, periodCf, overPool, excessSpreadFirstLoss);

        foreach (var (dc, before) in notNotes)
        {
            var applied = dc.CumWritedown - before;
            if (applied > PaymentCheckUnit)
                throw new DealModelingException(deal.DealName,
                    $"WRITEDOWN sized overPool wrote {applied:#,##0.00} down on {dc.Tranche.TrancheName} on " +
                    $"{periodCf.CashflowDate:MM/dd/yyyy}, which the engine does not count as a note. The notes " +
                    "would still stand above the pool by it and the same loss would be written down again. " +
                    "Name only note classes ahead of the notes in the write-down structure.");
        }
    }

    /// <summary>
    /// Absorb the period loss out of the excess spread swept by any ExcessInterest
    /// (XS) class in the group — the excess-spread first-loss layer, identified by
    /// TYPE (not by writedown-structure placement). Reduces the XS class's recorded
    /// interest for the period by the loss it absorbs (its cash shrinks with losses)
    /// and returns the shortfall — the loss beyond this period's excess spread —
    /// which the caller then cascades to the funded bonds. When the group has no
    /// ExcessInterest strip the loss passes through unchanged.
    /// </summary>
    /// <summary>The interest the excess-spread strip has been paid this period: what it can give up.</summary>
    private static double ExcessSpreadSwept(DynamicGroup dynGroup, PeriodCashflows periodCf)
    {
        return dynGroup.DynamicClasses.Where(dc => dc.IsExcessInterest)
            .SelectMany(dc => dc.DynamicTranches)
            .Select(dynTran => dynTran.GetCashflow(periodCf.CashflowDate))
            .Where(cf => cf != null)
            .Sum(cf => Math.Max(cf.Interest, 0));
    }

    private double AbsorbLossFromExcessSpread(DynamicGroup dynGroup, PeriodCashflows periodCf, double loss)
    {
        foreach (var leaf in dynGroup.DynamicClasses.Where(dc => dc.IsExcessInterest))
        {
            if (loss <= 0.005)
                break;

            foreach (var dynTran in leaf.DynamicTranches)
            {
                var cf = dynTran.GetCashflow(periodCf.CashflowDate);
                if (cf == null)
                    continue;

                var excessSpread = cf.Interest;
                if (excessSpread <= 0)
                    continue;

                var absorbed = Math.Min(excessSpread, loss);
                cf.Interest = excessSpread - absorbed; // XS releases less; it funded the loss
                // Report the loss XS absorbed via excess spread — period AND cumulative. Writing
                // `cf.Writedown` on its own bypassed the only place CumWritedown advances
                // (`DynamicClass.Writedown`, which XS never reaches because it has no principal),
                // so the strip reported a per-period writedown against a cumulative stuck at 0.
                dynTran.AbsorbWritedownFromExcessSpread(cf, absorbed);
                loss -= absorbed;
                if (loss <= 0.005)
                    break;
            }
        }

        return loss;
    }

    /// <summary>
    ///     The period's yield supplement overcollateralization (zero without a schedule). A class the
    ///     switch names is paid in full when it opens the period with no balance.
    /// </summary>
    private static double YsocAmount(IDeal deal, DynamicGroup dynGroup, DateTime paymentDate)
    {
        var ysoc = deal.OcTargetConfig?.Ysoc;
        if (ysoc == null)
            return 0;
        return ysoc.AmountOn(paymentDate, classes => classes.All(name =>
        {
            var dc = dynGroup.DynamicClasses.FirstOrDefault(c =>
                string.Equals(c.Tranche.TrancheName, name, StringComparison.OrdinalIgnoreCase));
            if (dc == null)
                throw new DealModelingException(deal.DealName,
                    $"The YSOC schedule switches once {name} is paid in full, and the deal has no class {name}.");
            return dc.Balance <= 0.005;
        }));
    }

    /// <summary>
    ///     Whether the OC target's step is in force: every class it names opens the period with no
    ///     balance, so it was paid in full on an earlier Payment Date; or, for a step on a date, the
    ///     period's collateral is dated after it.
    /// </summary>
    private static bool OcSteppedDown(IDeal deal, DynamicGroup dynGroup, DateTime cashflowDate)
    {
        var stepDown = deal.OcTargetConfig?.StepDown;
        if (stepDown == null)
            return false;
        if (stepDown.AfterDate is { } after)
            return cashflowDate > after;
        return stepDown.Classes.All(name =>
        {
            var dc = dynGroup.DynamicClasses.FirstOrDefault(c =>
                string.Equals(c.Tranche.TrancheName, name, StringComparison.OrdinalIgnoreCase));
            if (dc == null)
                throw new DealModelingException(deal.DealName,
                    $"The OC target steps down once {name} is paid in full, and the deal has no class {name}.");
            return dc.Balance <= 0.005;
        });
    }

    /// <summary>
    ///     The balance the overcollateralization is measured on: the Adjusted Pool Balance, the pool
    ///     less the period's YSOC, never below zero. Without a YSOC it is the pool.
    /// </summary>
    private static double OcBase(DynamicGroup dynGroup, double poolBalance) =>
        Math.Max(poolBalance - dynGroup.GetVariable("ysoc_amount"), 0);

    /// <summary>
    /// Calculate how much OC should be released to CERTIFICATE.
    /// This is called BEFORE principal allocation to reserve funds for OC release.
    /// </summary>
    private double CalculateOcRelease(IDeal deal, DynamicGroup dynGroup, PeriodCashflows periodCf, double totalPrincipal)
    {
        var ocConfig = deal.OcTargetConfig;
        if (ocConfig == null)
            return 0;

        var poolBalance = dynGroup.PoolTheNotesStandAgainst(periodCf); // End of period pool balance
        var ocBase = OcBase(dynGroup, poolBalance); // the Adjusted Pool Balance on a YSOC deal
        var noteBalance = dynGroup.Balance(); // Current note balance

        // Calculate what OC would be if all principal went to notes
        var projectedNoteBalance = Math.Max(0, noteBalance - totalPrincipal);
        var projectedOc = ocBase - projectedNoteBalance;

        // Calculate target OC using the configured formula
        var targetOc = ocConfig.CalculateTargetOc(poolBalance, ocBase,
            ocConfig.StepDown != null && dynGroup.GetVariable("oc_stepped_down") > 0.5);

        // If projected OC exceeds target, release the excess
        if (projectedOc > targetOc)
            return projectedOc - targetOc;

        return 0;
    }

    /// <summary>
    ///     Pay Excess cashflows to Excess Structure
    /// Two Routes:
    /// 1. If OC below target: Pay excess interest to notes (turbo paydown) to build OC
    /// 2. If OC above target: Pay the pre-calculated OC release to certificates
    /// Returns remaining available interest after turbo/release.
    /// </summary>
    /// <summary>
    ///     Pay the excess-servicing IO strip (Class A-IO-S) its strip from the
    ///     period servicing fee. The strip is identified by
    ///     <c>DealStructure.PayFrom == ExcessServicing</c> (assigned by
    ///     <see cref="GraamFlows.Api.Transformers.UnifiedWaterfallBuilder"/> for a
    ///     non-residual Reference/IOS IO tranche). The servicing fee was already
    ///     deducted from collateral interest before the waterfall, so paying the
    ///     strip from it neither reduces nor draws on the interest available to the
    ///     offered classes — it is a redirect of the fee, mirroring the reference
    ///     deal models' <c>serv_fee_rate</c> strip. The amount is the tranche's own
    ///     coupon on its notional when one is supplied, otherwise the full servicing
    ///     fee, capped at the fee actually collected.
    /// </summary>
    private void PayExcessServicingStep(DynamicGroup dynGroup, IRateProvider rateProvider,
        PeriodCashflows periodCf, IEnumerable<DynamicTranche> allTranches)
    {
        var serviceFee = periodCf.ServiceFee;
        if (serviceFee <= 0)
            return;

        var allTranchesList = allTranches?.ToList();
        var stripTranches = dynGroup.DynamicClasses
            .SelectMany(dc => dc.DynamicTranches)
            .Where(dt => dt.DealStructure != null &&
                         dt.DealStructure.PayFromEnum == PayFromEnum.ExcessServicing);

        foreach (var dynTran in stripTranches)
        {
            var cf = dynTran.GetCashflow(periodCf.CashflowDate);
            var stripDue = dynTran.Interest(cf, rateProvider, allTranchesList);
            if (stripDue <= 0)
                stripDue = serviceFee;
            var toPay = Math.Min(stripDue, serviceFee);
            if (toPay > 0)
                dynTran.PayInterest(cf, rateProvider, null, allTranchesList, toPay);
        }
    }

    private double PayExcessTurboStep(IDeal deal, DynamicGroup dynGroup, PeriodCashflows periodCf,
        double availableInterest, IRateProvider rateProvider, List<DynamicTranche> allTranches)
    {
        if (deal.ExcessTurboToPool)
            return PayExcessTurboToPool(deal, dynGroup, periodCf, availableInterest);

        // Read OC config directly from deal
        var ocConfig = deal.OcTargetConfig;
        if (ocConfig == null)
            return availableInterest; // No OC target configured

        if (dynGroup.OutsideOvercollateralizationClasses.Count > 0)
            return PayExcessTurboWithOutsideNotes(dynGroup, periodCf, availableInterest, ocConfig,
                rateProvider, allTranches);

        // Get pool and note balances
        var poolBalance = dynGroup.GetVariable("collat_balance");
        var ocBase = OcBase(dynGroup, poolBalance); // the Adjusted Pool Balance on a YSOC deal
        var noteBalance = dynGroup.Balance();
        var currentOc = ocBase - noteBalance;

        // Calculate target OC using the configured formula
        var targetOc = ocConfig.CalculateTargetOc(poolBalance, ocBase,
            ocConfig.StepDown != null && dynGroup.GetVariable("oc_stepped_down") > 0.5);

        // Check if we have a pre-calculated OC release amount (from principal allocation)
        var ocReleaseAmount = dynGroup.GetVariable("oc_release_amount");

        if (ocReleaseAmount > 0 && dynGroup.ReleasePayable != null)
        {
            // Pay the OC release to CERTIFICATE. What the structure could not place stays held,
            // and is paid to the certificate with the rest of the principal the steps leave.
            _ocReleasePaid += Spend(dynGroup.ReleasePayable.PaySp(null, periodCf.CashflowDate, ocReleaseAmount,
                () => { }));
        }
        else if (currentOc < targetOc && availableInterest > 0)
        {
            // OC below target - turbo pay notes to build OC
            var shortfall = targetOc - currentOc;
            var turboAmount = Math.Min(availableInterest, shortfall);

            if (turboAmount > 0)
            {
                // Pay down notes (reduces note balance, increases OC)
                // Track actual amount absorbed — if notes are fully paid off,
                // PaySp won't absorb anything and funds should remain available.
                var turboPayable = dynGroup.TurboPayable ?? dynGroup.ScheduledPayable;
                if (turboPayable != null)
                    availableInterest -= Spend(turboPayable.PaySp(null, periodCf.CashflowDate, turboAmount,
                        () => { }));
            }
        }

        return availableInterest;
    }

    /// <summary>
    ///     EXCESS_TURBO on a deal with notes paid outside the overcollateralization (Exeter's Class
    ///     N). Exeter pays, after the notes' interest, the Principal Payment Amount (what brings the
    ///     notes the OC is measured on down to the pool less the target), then Class N's interest,
    ///     then its principal, then the certificateholders, all out of one pot of Available Funds.
    ///     Here the principal steps have paid the notes, and the principal above what the target
    ///     needs was held back as the OC release; so this step:
    ///     <list type="number">
    ///         <item>turbo-pays the notes from the interest left while the OC is below target, as the
    ///         step does on any deal (no release is held back then);</item>
    ///         <item>pays each outside note, most senior first, its interest due (with any shortfall
    ///         carried) and then, note by note, its principal, out of the interest left and the
    ///         principal held back for the release, interest first for interest and release first for
    ///         principal;</item>
    ///         <item>pays what is left of the release to the release structure (the certificate), as
    ///         the step does on any deal. The interest left goes on to EXCESS_RELEASE.</item>
    ///     </list>
    ///     A note paid nothing still accrues its coupon as a shortfall.
    /// </summary>
    private double PayExcessTurboWithOutsideNotes(DynamicGroup dynGroup, PeriodCashflows periodCf,
        double availableInterest, OcTargetConfig ocConfig, IRateProvider rateProvider,
        List<DynamicTranche> allTranches)
    {
        var date = periodCf.CashflowDate;
        var poolBalance = dynGroup.GetVariable("collat_balance");
        var ocBase = OcBase(dynGroup, poolBalance);
        var currentOc = ocBase - dynGroup.Balance();
        var targetOc = ocConfig.CalculateTargetOc(poolBalance, ocBase,
            ocConfig.StepDown != null && dynGroup.GetVariable("oc_stepped_down") > 0.5);
        var release = Math.Max(dynGroup.GetVariable("oc_release_amount"), 0);

        if (release <= 0 && currentOc < targetOc && availableInterest > 0)
        {
            var turboAmount = Math.Min(availableInterest, targetOc - currentOc);
            var turboPayable = dynGroup.TurboPayable ?? dynGroup.ScheduledPayable;
            if (turboAmount > 0 && turboPayable != null)
                availableInterest -= Spend(turboPayable.PaySp(null, date, turboAmount, () => { }));
        }

        var releaseUsed = 0.0;
        double Pot() => Math.Max(availableInterest, 0) + (release - releaseUsed);

        // Each outside note's interest, from the interest left first.
        foreach (var cls in dynGroup.OutsideOvercollateralizationClasses)
        {
            var paid = cls.PayInterest(null, date, Pot(), rateProvider, allTranches);
            var fromInterest = Math.Min(paid, Math.Max(availableInterest, 0));
            availableInterest -= fromInterest;
            releaseUsed += paid - fromInterest;
        }

        // Then each one's principal, from the released principal first.
        foreach (var cls in dynGroup.OutsideOvercollateralizationClasses)
        {
            var amount = Math.Min(Pot(), cls.Balance);
            if (amount <= 0.005)
                continue;
            var paid = Spend(cls.PaySp(null, date, amount, () => { }));
            var fromRelease = Math.Min(paid, release - releaseUsed);
            releaseUsed += fromRelease;
            availableInterest -= paid - fromRelease;
        }

        _ocReleasePaid += releaseUsed;
        var releaseLeft = release - releaseUsed;
        if (releaseLeft > 0.005 && dynGroup.ReleasePayable != null)
            _ocReleasePaid += Spend(dynGroup.ReleasePayable.PaySp(null, date, releaseLeft, () => { }));

        return availableInterest;
    }

    /// <summary>
    ///     How far a measured payment may be from what was expected before the run stops. A
    ///     pro-rata split drops up to a unit when its last class retires, and sub-cent payments are
    ///     not recorded, so a cent stops correct deals.
    /// </summary>
    private const double PaymentCheckUnit = 1.0;

    /// <summary>
    ///     EXCESS_TURBO with a target of zero: the interest the steps ahead left pays the notes
    ///     principal until the funded classes are down to the pool. That is excess spread covering
    ///     the period's loss, and any earlier loss still standing between the notes and the pool.
    ///     <para>
    ///         It pays as recovery principal through the recovery structure as this period's rules
    ///         leave it, which is what the built-in excess-spread rule pays through, so a deal moved
    ///         from that rule to this step pays the same classes the same way, trigger switches
    ///         included. It spends what the structure reports it paid: what the classes could not
    ///         take stays with the interest and goes on to the next step.
    ///     </para>
    ///     <para>
    ///         Three things stop the run, each measured to a unit: a payment to a class that is not
    ///         a note (a structure may name one, a zero-balance residual say, as long as it is never
    ///         paid); a negative payment to a note (a structure that nets between classes); and a
    ///         structure that pays more than it was given (a forced paydown, or a tranche filed
    ///         under another class, which records its share of the class's payment twice). Since
    ///         a class takes at most its balance, the last is also the only way a payment can
    ///         exceed what the classes' balances fell by.
    ///     </para>
    /// </summary>
    private double PayExcessTurboToPool(IDeal deal, DynamicGroup dynGroup, PeriodCashflows periodCf,
        double availableInterest)
    {
        var payable = dynGroup.RecoveryPayable;
        // With WRITEUP the turbo also pays back what is still written down: it pays the notes down to
        // the pool less those write-downs, and WRITEUP restores the classes by the same amount, so
        // the notes end level with the pool (graam-harmony#6199 D7).
        var downTo = dynGroup.PoolTheNotesStandAgainst(periodCf) - (deal.WritesUp ? WrittenDown(dynGroup) : 0.0);
        var amount = Math.Min(availableInterest, Math.Max(dynGroup.Balance() - downTo, 0));
        if (amount <= 0.005 || payable == null)
            return availableInterest;

        var date = periodCf.CashflowDate;

        static double PrincipalRecorded(DynamicClass dc, DateTime on) =>
            dc.Cashflows.TryGetValue(dc.AdjustedCashflowDate(on), out var cf)
                ? cf.ScheduledPrincipal + cf.UnscheduledPrincipal
                : 0.0;

        var before = dynGroup.DynamicClasses.Select(dc => (Class: dc, Paid: PrincipalRecorded(dc, date))).ToList();

        var receipt = payable.PayRp(null, date, amount, () => { });

        foreach (var (dc, paidBefore) in before)
        {
            var paid = PrincipalRecorded(dc, date) - paidBefore;
            if (dynGroup.DealClasses?.Contains(dc) == true)
            {
                // A forced paydown with a bare class as its support "pays" the support a negative
                // amount: the total is what it was given and only the class shows it.
                if (paid < -PaymentCheckUnit)
                    throw new DealModelingException(deal.DealName,
                        $"EXCESS_TURBO with a target of zero recorded a payment of {paid:#,##0.00} to " +
                        $"{dc.Tranche.TrancheName} on {date:MM/dd/yyyy}. A structure that nets a payment " +
                        "between classes takes principal from a note to pay another.");
                continue;
            }

            if (Math.Abs(paid) > PaymentCheckUnit)
                throw new DealModelingException(deal.DealName,
                    $"EXCESS_TURBO with a target of zero paid {paid:#,##0.00} to {dc.Tranche.TrancheName} on " +
                    $"{date:MM/dd/yyyy}, which the engine does not count as a note. The step pays the notes " +
                    "down to the pool through the recovery structure, and that structure paid a class that is " +
                    "not a note.");
        }

        if (receipt.Paid > amount + PaymentCheckUnit)
            throw new DealModelingException(deal.DealName,
                $"EXCESS_TURBO with a target of zero gave the recovery structure {amount:#,##0.00} on " +
                $"{date:MM/dd/yyyy} and it paid {receipt.Paid:#,##0.00}. A structure that pays more than it " +
                "is given pays out cash the period does not have: a forced paydown, or a tranche filed " +
                "under another class, which records its share of that class's payment a second time.");

        return availableInterest - Spend(receipt);
    }

    /// <summary>
    /// Deposit to reserve account to reach target amount.
    /// Priority 18 in EART231 waterfall.
    /// Returns remaining available funds after deposit.
    /// </summary>
    private double PayReserveDepositStep(DynamicGroup dynGroup, PeriodCashflows periodCf,
        double availableInterest)
    {
        var reserve = dynGroup.FundsAccount;
        if (reserve == null)
            return availableInterest;

        var poolBalance = dynGroup.GetVariable("collat_balance");
        var noteBalance = dynGroup.Balance();
        // A step-down's test reads the Adjusted Pool Balance on a YSOC deal, the pool otherwise.
        var measured = OcBase(dynGroup, poolBalance);

        // Calculate deposit needed to reach target
        var depositNeeded = reserve.DepositNeeded(poolBalance, noteBalance, measured);
        // Nothing is deposited out of an overdraft (and the overdraft is not cancelled).
        var deposit = Math.Max(Math.Min(availableInterest, depositNeeded), 0);

        if (deposit > 0)
            reserve.Credit(deposit);

        // Release any excess above effective target back to available funds
        var excess = reserve.ExcessBalance(poolBalance, noteBalance, measured);
        if (excess > 0)
        {
            reserve.Debit(excess);
            availableInterest += excess;
        }

        // Record reserve cashflow for the period
        reserve.RecordCashflow(periodCf.CashflowDate);

        return availableInterest - deposit;
    }

    /// <summary>
    /// Release remaining excess to certificateholders.
    /// Records as Interest (not Principal) on certificate cashflows to avoid
    /// conflicting with UpdateCertificateBalance's balance-derived principal tracking.
    /// </summary>
    private void PayExcessReleaseStep(DynamicGroup dynGroup, PeriodCashflows periodCf,
        double availableInterest)
    {
        if (availableInterest <= 0)
            return;

        // Release the excess to the EXCESS_RELEASE structure's classes IN ORDER.
        // e.g. SEQ(XS, R) sends the excess to the XS excess-spread strip first,
        // then R — earlier this ignored the structure and dumped it onto every
        // Certificate class, so an XS strip listed first got nothing while the
        // residual Certificate scooped it all (#1714). The first recipient (the
        // excess-spread / residual sweeper) takes the remainder as interest.
        //
        // Descend the structure recursively (ordered) so a nested SEQ/PRORATA
        // release — SEQ(SEQ(XS), R) — still yields XS as the first recipient
        // rather than silently dropping it (a flat OfType<DynamicClass>() misses
        // the inner SequentialStructure and reopens #1714).
        // An EXCESS step's structure lands in ExcessPayable (SET_EXCESS_STRUCT),
        // an EXCESS_RELEASE step's in ReleasePayable (SET_RELEASE_STRUCT) — but both
        // step types execute HERE. Reading only ReleasePayable meant a deal whose
        // waterfall declared EXCESS(SINGLE(Sub)) with no Certificate class silently
        // DESTROYED the residual interest every period: recipients resolved empty
        // and availableInterest was zeroed by the caller (graam-flows#68, found on
        // the CLO-native path where the equity tranche is a plain note class).
        var recipients = ReleaseRecipientsInOrder(dynGroup.ReleasePayable ?? dynGroup.ExcessPayable).ToList();
        if (!recipients.Any())
            // No release/excess structure — fall back to the OC certificate(s).
            recipients = dynGroup.DynamicClasses
                .Where(dc => dc.Tranche.TrancheTypeEnum == TrancheTypeEnum.Certificate)
                .ToList();

        var remaining = availableInterest;
        foreach (var cls in recipients)
        {
            if (remaining <= 0.01)
                break;

            // WHERE the released interest must land depends on how the recipient is serialized:
            //   - A Certificate / OC class is output from its CLASS cashflow — ConvertToResponse
            //     SKIPS Certificate per-tranche cashflows (they track balance in ClassCashflows),
            //     and UpdateCertificateBalance writes that same class cashflow. Crediting the
            //     per-tranche cashflow here dropped the excess from the output entirely: the
            //     certificate showed $0 interest and ~all net interest went unaccounted
            //     (graam-flows#32, harmony PAID 2026-2). Credit the class cashflow so the release
            //     lands where the output reads it (UpdateCertificateBalance only touches
            //     balance/principal, never Interest, so the two don't conflict).
            if (cls.Tranche.TrancheTypeEnum == TrancheTypeEnum.Certificate)
            {
                cls.GetCashflow(periodCf.CashflowDate).Interest += remaining;
                remaining = 0;
                continue;
            }

            //   - Any other recipient (an XS / residual-interest strip) is output from its
            //     per-TRANCHE cashflows. Split the release across the recipient class's tranches —
            //     balance-weighted, even split when balances are 0 — so a multi-tranche (combined /
            //     exchangeable) class receives the amount ONCE, not once per tranche (#1714).
            var tranches = cls.DynamicTranches;
            if (tranches == null || tranches.Count == 0)
                continue;
            var totalBal = tranches.Sum(t => t.GetCashflow(periodCf.CashflowDate).BeginBalance);
            foreach (var dynTran in tranches)
            {
                var cf = dynTran.GetCashflow(periodCf.CashflowDate);
                var share = totalBal > 0.01
                    ? remaining * (cf.BeginBalance / totalBal)
                    : remaining / tranches.Count;
                cf.Interest += share;
            }
            remaining = 0; // first (residual) recipient sweeps the excess
        }
    }

    /// <summary>
    ///     Leaf recipient classes of an EXCESS_RELEASE structure, in order,
    ///     descending nested SEQ / PRORATA payables. A DynamicClass is a leaf;
    ///     any other payable is a container whose ordered children are walked.
    /// </summary>
    private static IEnumerable<DynamicClass> ReleaseRecipientsInOrder(IPayable payable)
    {
        if (payable == null)
            yield break;
        if (payable is DynamicClass dc)
        {
            yield return dc;
            yield break;
        }
        var children = payable.GetChildren();
        if (children == null)
            yield break;
        foreach (var child in children)
        foreach (var leaf in ReleaseRecipientsInOrder(child))
            yield return leaf;
    }

    /// <summary>
    ///     Cap Carryover step for Private RMBS with WAC-capped coupons.
    ///     When a tranche coupon is limited by the Net WAC Rate (e.g., MIN(fixed, eff_wac)),
    ///     the shortfall accumulates as AccumInterestShortfall on each tranche cashflow.
    ///     This step uses available excess cashflow to pay back those accumulated shortfalls
    ///     sequentially per the Cap Carryover payable structure.
    /// </summary>
    private double PayCapCarryoverStep(DynamicGroup dynGroup, PeriodCashflows periodCf,
        double availableInterest)
    {
        if (dynGroup.CapCarryoverPayable == null || availableInterest <= 0)
            return availableInterest;

        // Walk the payable structure and pay back accumulated interest shortfalls
        var totalPaid = dynGroup.CapCarryoverPayable.PayInterestShortfall(
            periodCf.CashflowDate, availableInterest);

        return availableInterest - totalPaid;
    }

    /// <summary>
    ///     Pay supplemental subordinate reduction amount.
    ///     If the aggregate balance of offered tranches exceeds the cap percentage of pool balance,
    ///     the excess is paid down as principal via the supplemental payable structure.
    /// </summary>
    /// <summary>
    /// Supplemental Reduction: replaces CSCAP by computing credit support and redirecting
    /// excess principal from seniors to subordinates when support exceeds the cap.
    /// Uses the same math as EnhancementCapStructure.CalcExcessEnhancement.
    ///
    /// Senior tranches = tranches exclusive to the primary waterfall (AH, A1/A1H, B-classes).
    /// Sub tranches = tranches in the cap overflow (M1/M1H, M2A/M2AH, M2B/M2BH).
    /// The cap variable (SupplSubReduAmt, typically 5.5%) is the maximum credit support level.
    /// </summary>
    private double PaySupplementalReductionStep(DynamicGroup dynGroup, PeriodCashflows periodCf,
        double availableSchedPrin)
    {
        if (dynGroup.SupplementalPayable == null ||
            dynGroup.SupplementalCapVariable == null ||
            dynGroup.SupplementalOfferedTranches == null ||
            dynGroup.SupplementalSeniorTranches == null)
            return availableSchedPrin;

        if (availableSchedPrin < 0.01)
            return availableSchedPrin;

        var cap = dynGroup.GetVariable(dynGroup.SupplementalCapVariable, periodCf.CashflowDate);

        // Sum balances for senior-only and sub tranches
        var senBal = 0.0;
        foreach (var name in dynGroup.SupplementalSeniorTranches)
        {
            var dc = dynGroup.ClassByName(name);
            if (dc != null) senBal += dc.Balance;
        }

        var subBal = 0.0;
        foreach (var name in dynGroup.SupplementalOfferedTranches)
        {
            var dc = dynGroup.ClassByName(name);
            if (dc != null) subBal += dc.Balance;
        }

        // Credit support if all principal goes to seniors:
        // cs = 1 - (senBal - prin) / (senBal - prin + subBal)
        var adjSenBal = senBal - availableSchedPrin;
        var total = adjSenBal + subBal;
        if (total <= 0) return availableSchedPrin;

        var expectedSupport = 1.0 - adjSenBal / total;
        if (double.IsNaN(expectedSupport) || double.IsInfinity(expectedSupport))
            return availableSchedPrin;

        double subPrin = 0;
        if (expectedSupport > cap)
        {
            var excess = expectedSupport - cap;
            var excessAmt = excess * total;
            excessAmt = Math.Min(excessAmt, availableSchedPrin);
            subPrin = excessAmt;
        }

        // Balance overflow: if remaining senior principal exceeds senior balance
        var senPrin = availableSchedPrin - subPrin;
        if (senPrin > senBal)
        {
            var overflow = senPrin - senBal;
            senPrin = senBal;
            subPrin += overflow;
        }
        if (subPrin > subBal)
        {
            var overflow = subPrin - subBal;
            subPrin = subBal;
            senPrin += overflow;
        }

        if (subPrin < 0.01)
            return availableSchedPrin;

        // Distribute subordinate portion through the supplemental payable
        dynGroup.SupplementalPayable.PaySp(null, periodCf.CashflowDate, subPrin, () => { });
        return availableSchedPrin - subPrin;
    }

    /// <summary>
    /// Test triggers and record results without executing termination or pay rules.
    /// Used by ComposableStructure to defer termination until after the waterfall steps.
    /// </summary>
    /// <summary>
    /// Check if a payable tree contains an EnhancementCapStructure (CSCAP) node.
    /// </summary>
    private static bool ContainsEnhancementCap(IPayable? payable)
    {
        if (payable == null) return false;
        if (payable is PayableStructures.EnhancementCapStructure) return true;

        var children = payable.GetChildren();
        if (children == null) return false;

        var queue = new Queue<IPayable>(children);
        while (queue.Count > 0)
        {
            var child = queue.Dequeue();
            if (child is PayableStructures.EnhancementCapStructure) return true;
            var sub = child.GetChildren();
            if (sub != null)
                foreach (var s in sub)
                    queue.Enqueue(s);
        }
        return false;
    }

    private List<TriggerValue> TestAndRecordTriggers(DynamicGroup dynGroup, IList<ITrigger> triggers,
        PeriodCashflows adjPeriodCf)
    {
        var triggerValues = TestTriggers(triggers, dynGroup, adjPeriodCf.CashflowDate, adjPeriodCf);
        foreach (var triggerResult in triggerValues)
            dynGroup.AddTriggerResult(adjPeriodCf.CashflowDate, triggerResult.TriggerName,
                triggerResult.NumericValue, triggerResult.RequiredValue, triggerResult.TriggerResult);
        return triggerValues;
    }

    public override List<InputField> GetInputs(IDeal deal)
    {
        var fields = new List<InputField>();
        fields.Add(new InputField("Prepayment", "CPR,SMM".Split(',')));
        fields.Add(new InputField("Default", "CDR,MDR".Split(',')));
        fields.Add(new InputField("Severity"));

        foreach (var dealVar in deal.DealVariables.Where(dv => dv.IsForecastable))
            fields.Add(new InputField(dealVar.VariableName));

        foreach (var dealTrigger in deal.DealTriggers.Where(dt => !dt.IsMandatory))
            if (dealTrigger.PossibleValues != null)
                fields.Add(new InputField(dealTrigger.TriggerName, dealTrigger.PossibleValues.Split(',')));
            else
                fields.Add(new InputField(dealTrigger.TriggerName));

        return fields;
    }
}
