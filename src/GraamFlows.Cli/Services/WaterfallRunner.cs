using GraamFlows.Api.Models;
using GraamFlows.Api.Transformers;
using GraamFlows.Api.Validation;
using GraamFlows.Assumptions;
using GraamFlows.Domain;
using GraamFlows.Factories;
using GraamFlows.Objects.DataObjects;
using GraamFlows.Objects.TypeEnum;
using GraamFlows.Objects.Util;
using GraamFlows.RulesEngine;
using GraamFlows.Waterfall.MarketTranche;

namespace GraamFlows.Cli.Services;

public class WaterfallResult
{
    public Dictionary<string, List<TrancheCashflowDto>> TrancheCashflows { get; set; } = new();
    public CollateralCashflows? CollateralCashflows { get; set; }
    public List<TriggerResultDto> TriggerResults { get; set; } = new();
    public DateTime? TerminationDate { get; set; }
    public WaterfallSummaryDto Summary { get; set; } = new();
}

public class WaterfallRunner
{
    public WaterfallResult Run(
        DealModelFile dealModel,
        List<IAsset> assets,
        DateTime projectionDate,
        double cpr,
        double cdr,
        double sev,
        double dq,
        Dictionary<string, FactorEntry>? factors = null,
        bool runToCall = false,
        bool useAbsPrepayment = false,
        IReadOnlyCollection<string>? callTriggerNames = null)
    {
        // Same guard the HTTP boundary applies, reusing the same policy and wording
        // rather than a second copy of the bounds (graam-harmony #4476). Without it
        // `--cpr 1000` used to mint NaN and now silently saturates to a full-prepay
        // projection, which is worse: the run looks plausible and reports nothing.
        var validationError = AssumptionValidation.Validate(new CalcCollateralRequest
        {
            ProjectionDate = projectionDate,
            Assumptions = new AssumptionsDto
            {
                Cpr = cpr,
                Cdr = cdr,
                Severity = sev,
                Delinquency = dq,
                // The CLI has no advancing switch: both CreateAbsAssumptions and the
                // 4-arg CreateConstAssumptions hardcode it, so validate the value the
                // engine will actually use.
                Advancing = 100.0,
                PrepaymentType = useAbsPrepayment ? "ABS" : "CPR",
            },
        });
        if (validationError != null)
            throw new ArgumentException(validationError);

        // Resolve the call basis BEFORE anything is built, so a basis that names no trigger on
        // this deal is rejected rather than quietly running to maturity under a to-call label.
        var callForecasts = ResolveCallForecasts(dealModel, runToCall, callTriggerNames);

        // Propagate closing date from top-level DealModelFile to DealDto
        if (dealModel.ClosingDate.HasValue && !dealModel.Deal.ClosingDate.HasValue)
            dealModel.Deal.ClosingDate = dealModel.ClosingDate;

        // Build deal structure from DTO
        var deal = BuildDeal(dealModel.Deal, projectionDate, factors);
        foreach (var asset in assets)
            deal.Assets.Add(asset);

        // Create assumptions
        var anchorAbsT = DateUtil.CalcAbsT(projectionDate);

        // Extract weighted average remaining term (WAM) for ABS-to-SMM amortization adjustment
        // This ensures the SMM conversion accounts for balance declining from scheduled amortization
        var wam = dealModel.PoolStratification?.WeightedAverageRemainingTerm.HasValue == true
            ? (int)Math.Round(dealModel.PoolStratification.WeightedAverageRemainingTerm.Value)
            : 0;

        // Use ABS prepayment convention for Auto ABS deals (prepay as % of original balance)
        // Otherwise use standard CPR convention (prepay as % of current balance)
        var assumps = useAbsPrepayment
            ? DealLevelAssumptions.CreateAbsAssumptions(projectionDate, anchorAbsT, cpr, cdr, sev, dq, 0, wam)
            : DealLevelAssumptions.CreateConstAssumptions(projectionDate, anchorAbsT, cpr, cdr, sev, dq);

        // Engage the call, as resolved before the deal was built.
        if (callForecasts.Count > 0)
            foreach (var (triggerName, groupNum) in callForecasts)
                assumps.AddTriggerForecast(triggerName, groupNum, true);
        else if (runToCall)
            assumps.RunToCall = true;

        // Create rate provider
        var rateProvider = new ConstantRateProvider(5.0);

        // Create CfCore and generate cashflows
        var cfCore = new CfCore(projectionDate, deal);
        var collateralCashflows = cfCore.GenerateAssetCashflows(rateProvider, assumps);
        var dealCashflows = cfCore.GenerateTrancheCashflows(collateralCashflows, rateProvider, assumps);

        // Convert to result
        return ConvertToResult(dealCashflows, collateralCashflows, projectionDate);
    }

    /// <summary>
    ///     Which trigger forecasts engage the call, as (triggerName, groupNum) pairs.
    /// </summary>
    /// <remarks>
    ///     <see cref="DealLevelAssumptions.RunToCall" /> is the blunt instrument: it forecasts
    ///     EVERY optional trigger the deal declares as always-triggering, so a deal carrying both
    ///     a dated optional redemption and a balance clean-up runs to whichever the deal happens
    ///     to declare — a basis nobody chose (graam-flows#88). When the caller names the triggers
    ///     it means, forecast exactly those and nothing else.
    /// </remarks>
    private static List<(string TriggerName, string GroupNum)> ResolveCallForecasts(
        DealModelFile dealModel, bool runToCall, IReadOnlyCollection<string>? callTriggerNames)
    {
        var forecasts = new List<(string, string)>();
        if (!runToCall || callTriggerNames is not { Count: > 0 })
            return forecasts;

        var wanted = new HashSet<string>(callTriggerNames, StringComparer.OrdinalIgnoreCase);
        foreach (var triggerDto in dealModel.Deal.Triggers ?? [])
            if (wanted.Contains(triggerDto.TriggerName))
                forecasts.Add((triggerDto.TriggerName, triggerDto.GroupNum));

        if (forecasts.Count == 0)
            throw new InvalidOperationException(
                $"No trigger on deal '{dealModel.Deal.DealName}' matches the requested call basis " +
                $"[{string.Join(", ", callTriggerNames)}]. Running with no call engaged would report a " +
                "to-maturity result under a to-call label.");

        return forecasts;
    }

    private static IDeal BuildDeal(DealDto dto, DateTime factorDate, Dictionary<string, FactorEntry>? factors = null)
    {
        var deal = new Deal(dto.DealName, factorDate);
        // Always use ComposableStructure as it's the only supported engine
        deal.CashflowEngine = "ComposableStructure";
        deal.WaterfallType = "ComposableStructure";
        deal.InterestTreatment = dto.InterestTreatment ?? "Guaranteed";
        // Same two fields the API controller maps. Omitting them here does not fall back
        // to a default — it DISCARDS a value the caller stated, which is the one failure
        // the throw-on-unrecognised design cannot catch.
        deal.CollateralAccrualStartDate = dto.CollateralAccrualStartDate;
        deal.FirstPeriodCollateralPolicy = dto.FirstPeriodCollateralPolicy;
        // Force the parse HERE. The enum is otherwise only read inside the pre-boundary
        // branch, so a typo threw on a deal that happens to have a stub and ran silently
        // on one that does not — the same string rejected or accepted depending on the
        // collateral. Reading it at build makes the rejection a property of the request.
        _ = deal.FirstPeriodCollateralPolicyEnum;

        var dealStructures = dto.DealStructures ?? dto.ClassGroups;
        UnifiedWaterfallBuilder.RefuseUnreadPayFrom(dto.Tranches, dto.UnifiedWaterfall,
            dealStructures != null && dealStructures.Any());
        var dealVariables = dto.DealVariables ?? dto.Variables;

        // Build tranches
        foreach (var trancheDto in dto.Tranches)
        {
            var effectiveFactor = trancheDto.Factor;
            var effectiveOriginalBalance = trancheDto.OriginalBalance;

            if (factors != null && factors.TryGetValue(trancheDto.TrancheName, out var factorEntry))
            {
                if (factorEntry.Balance.HasValue)
                {
                    effectiveOriginalBalance = factorEntry.Balance.Value;
                    effectiveFactor = 1.0;
                }
                else if (factorEntry.Factor.HasValue)
                {
                    effectiveFactor = factorEntry.Factor.Value;
                }
            }

            var tranche = new Tranche
            {
                TrancheName = trancheDto.TrancheName,
                DealName = dto.DealName,
                OriginalBalance = effectiveOriginalBalance,
                Factor = effectiveFactor,
                WrittenDown = trancheDto.WrittenDown ?? 0,
                CouponType = trancheDto.CouponType,
                FixedCoupon = trancheDto.FixedCoupon ?? 0,
                FloaterSpread = trancheDto.FloaterSpread ?? 0,
                ResetSlope = trancheDto.ResetSlope ?? 0,
                FloaterIndex = trancheDto.FloaterIndex,
                Cap = trancheDto.Cap,
                Floor = trancheDto.Floor,
                PayFrequency = trancheDto.PayFrequency,
                PayDelay = trancheDto.PayDelay,
                PayDay = trancheDto.PayDay,
                DayCount = trancheDto.DayCount,
                BusinessDayConvention = trancheDto.BusinessDayConvention,
                CashflowType = trancheDto.CashflowType,
                TrancheType = MapTrancheType(trancheDto.TrancheType),
                ClassReference = trancheDto.ClassReference ?? trancheDto.TrancheName,
                FirstPayDate = trancheDto.FirstPayDate ?? factorDate,
                StatedMaturityDate = trancheDto.StatedMaturityDate ?? trancheDto.LegalMaturityDate ?? factorDate.AddYears(10),
                LegalMaturityDate = trancheDto.LegalMaturityDate ?? trancheDto.StatedMaturityDate?.AddYears(2) ?? factorDate.AddYears(12),
                // A class states its own DATED DATE when the document dates it before closing
                // (see TrancheDto.FirstSettleDate). Mapped HERE as well as in the API
                // controller: both readers consume the same DealDto, and a field only one of
                // them honours is worse than one neither honours, because the request looks
                // obeyed on whichever path the caller did not take.
                StatesAccrualStart = trancheDto.FirstSettleDate != null,
                FirstSettleDate = trancheDto.FirstSettleDate
                    ?? (dto.ClosingDate.HasValue
                    ? dto.ClosingDate.Value
                    : trancheDto.FirstPayDate.HasValue
                        ? trancheDto.FirstPayDate.Value.AddMonths(-1)
                        : factorDate),
                HolidayCalendar = "Settlement",
                CouponFormula = trancheDto.CouponFormula,
                StatedCoupon = trancheDto.StatedCoupon == true,
                GuaranteedMaturityDate = trancheDto.GuaranteedMaturityDate,
                OutsideOvercollateralization = trancheDto.OutsideOvercollateralization == true,
                Deal = deal,
                ReserveConfig = trancheDto.ReserveConfig?.ToConfig(dto.BalanceAtIssuance)
            };

            deal.Tranches.Add(tranche);
        }

        // Build deal structures
        if (dealStructures != null && dealStructures.Any())
            foreach (var dsDto in dealStructures)
            {
                var ds = new DealStructure
                {
                    DealName = dto.DealName,
                    ClassGroupName = dsDto.ClassGroupName,
                    SubordinationOrder = dsDto.SubordinationOrder,
                    PayFrom = dsDto.PayFrom,
                    GroupNum = dsDto.GroupNum,
                    ExchangableTranche = dsDto.ExchangableTranche,
                    ClassTags = dsDto.ClassTags,
                    NotionalWeights = dsDto.NotionalWeights,
                    NotionalEndDate = dsDto.NotionalEndDate,
                    NotionalSlice = dsDto.NotionalSlice?.ToSlice()
                };
                deal.DealStructures.Add(ds);
            }
        else
            foreach (var trancheDto in dto.Tranches.OrderBy(t => t.SubordinationOrder))
            {
                var ds = new DealStructure
                {
                    DealName = dto.DealName,
                    ClassGroupName = trancheDto.ClassReference ?? trancheDto.TrancheName,
                    SubordinationOrder = trancheDto.SubordinationOrder,
                    PayFrom = "Sequential",
                    GroupNum = trancheDto.GroupNum
                };
                deal.DealStructures.Add(ds);
            }

        // Build triggers
        if (dto.Triggers != null && dto.Triggers.Any())
            foreach (var triggerDto in dto.Triggers)
            {
                var trigger = new DealTrigger
                {
                    DealName = dto.DealName,
                    TriggerName = triggerDto.TriggerName,
                    TriggerType = triggerDto.TriggerType,
                    TriggerFormula = triggerDto.TriggerFormula,
                    TriggerParam = triggerDto.TriggerParam,
                    TriggerParam2 = triggerDto.TriggerParam2,
                    IsMandatory = triggerDto.IsMandatory,
                    PossibleValues = triggerDto.PossibleValues,
                    GroupNum = triggerDto.GroupNum,
                    RedemptionInterest = triggerDto.RedemptionInterest,
                    CallBasis = triggerDto.CallBasis
                };
                deal.DealTriggers.Add(trigger);
            }

        // Build pay rules
        var payRuleDtos = dto.PayRules ?? new List<PayRuleDto>();

        if (dto.Waterfall != null)
        {
            var generatedRules = WaterfallBuilder.BuildPayRules(dto.Waterfall);
            payRuleDtos = payRuleDtos.Concat(generatedRules).ToList();
        }

        if (dto.UnifiedWaterfall != null)
        {
            UnifiedWaterfallBuilder.ValidateSteps(dto.UnifiedWaterfall, dto.DealName);
            // A group backed by another deal is a nested waterfall, run by POST /api/waterfall. Built
            // here, the group would have no collateral and its child would never be run.
            if (UnderlyingWaterfall.States(dto))
                throw new InvalidOperationException(
                    $"Deal {dto.DealName}: a group backed by another deal's classes (underlying) is run by " +
                    "POST /api/waterfall; the CLI does not run nested waterfalls.");
            deal.DeclaresReserveDeposit = UnifiedWaterfallBuilder.DeclaresReserveDeposit(dto.UnifiedWaterfall);

            // Always use ComposableStructure as it's the only supported engine
            deal.CashflowEngine = "ComposableStructure";
            deal.WaterfallType = "ComposableStructure";
            if (dto.UnifiedWaterfall.ExecutionOrder != null && dto.UnifiedWaterfall.ExecutionOrder.Any())
                deal.ExecutionOrder = dto.UnifiedWaterfall.ExecutionOrder;

            UnifiedWaterfallBuilder.ValidateGroups(dto.UnifiedWaterfall, dto.DealName, composable: true);
            UnifiedWaterfallBuilder.ValidatePenaltyPeriods(dto);
            deal.AccretingPassThroughs = UnifiedWaterfallBuilder.AccretingPassThroughs(dto.UnifiedWaterfall,
                dto.Tranches.Select(t => t.TrancheName), dto.DealName, composable: true);
            if (dto.UnifiedWaterfall.Groups is { Count: > 0 } && dealStructures != null && dealStructures.Any())
                throw new InvalidOperationException(
                    $"Deal {dto.DealName}: the unified waterfall states collateral groups and the request " +
                    "states its deal structures itself. A group's classes are the ones its steps name: " +
                    "leave the deal structures out.");

            if (dealStructures == null || !dealStructures.Any())
            {
                deal.DealStructures.Clear();
                var generatedStructures =
                    UnifiedWaterfallBuilder.BuildDealStructures(dto.UnifiedWaterfall, dto.Tranches,
                        dto.ExchangeShares);
                foreach (var dsDto in generatedStructures)
                {
                    var ds = new DealStructure
                    {
                        DealName = dto.DealName,
                        ClassGroupName = dsDto.ClassGroupName,
                        SubordinationOrder = dsDto.SubordinationOrder,
                        PayFrom = dsDto.PayFrom,
                        GroupNum = dsDto.GroupNum,
                        ExchangableTranche = dsDto.ExchangableTranche,
                        NotionalWeights = dsDto.NotionalWeights,
                        NotionalEndDate = dsDto.NotionalEndDate,
                        NotionalSlice = dsDto.NotionalSlice?.ToSlice()
                    };
                    deal.DealStructures.Add(ds);
                }
            }

            var unifiedRules = UnifiedWaterfallBuilder.BuildPayRules(dto.UnifiedWaterfall);
            payRuleDtos = payRuleDtos.Concat(unifiedRules).ToList();

            if (dto.UnifiedWaterfall.Groups is { Count: > 0 })
            {
                var after = payRuleDtos.Count == 0 ? 0 : payRuleDtos.Max(r => r.Priority);
                payRuleDtos = payRuleDtos
                    .Concat(UnifiedWaterfallBuilder.BuildGroupPayRules(dto.UnifiedWaterfall, after)).ToList();
                deal.StatedGroups = UnifiedWaterfallBuilder.GroupSteps(dto.UnifiedWaterfall)
                    .Select(g => g.GroupNum).ToList();
                deal.PooledInterestGroups = UnifiedWaterfallBuilder.PooledInterestGroups(dto.UnifiedWaterfall);
            }
        }

        if (payRuleDtos.Any())
        {
            var order = 0;
            foreach (var ruleDto in payRuleDtos.OrderBy(r => r.Priority))
            {
                var rule = new PayRule
                {
                    DealName = dto.DealName,
                    RuleName = ruleDto.RuleName,
                    ClassGroupName = ruleDto.ClassGroupName,
                    Formula = ruleDto.Formula,
                    RuleExecutionOrder = order++
                };
                deal.PayRules.Add(rule);
            }
        }

        // Build deal variables
        if (dealVariables != null && dealVariables.Any())
            foreach (var varDto in dealVariables)
            {
                var variable = new DealVariables
                {
                    DealName = dto.DealName,
                    VariableName = varDto.VariableName,
                    VariableValue = varDto.VariableValue,
                    VariableValue2 = varDto.VariableValue2,
                    GroupNum = varDto.GroupNum,
                    IsForecastable = varDto.IsForecastable
                };
                deal.DealVariables.Add(variable);
            }

        // Set OC target config
        var ocTarget = dto.UnifiedWaterfall?.Steps
            .FirstOrDefault(s => s.Type.Equals("EXCESS_TURBO", StringComparison.OrdinalIgnoreCase))?.OcTarget;
        if (ocTarget != null)
        {
            var floorAmt = ocTarget.FloorAmt;
            if (floorAmt == 0 && ocTarget.FloorPct.HasValue && ocTarget.CutoffBalance.HasValue)
                floorAmt = ocTarget.FloorPct.Value * ocTarget.CutoffBalance.Value;

            // Only use initial pool balance when explicitly requested (useInitialBalance: true).
            // Default: use current pool balance per standard prospectus language like
            // "X% of aggregate Collateral Balance as of the end of the related collection period"
            double? initialPoolBalance = null;
            if (ocTarget.UseInitialBalance)
                initialPoolBalance = ocTarget.CutoffBalance ?? dto.BalanceAtIssuance;

            deal.OcTargetConfig = new OcTargetConfig
            {
                TargetPct = ocTarget.TargetPct,
                FloorAmt = floorAmt,
                InitialPoolBalance = initialPoolBalance > 0 ? initialPoolBalance : null,
                FormulaType = ocTarget.FormulaType ?? "max",
                FullTurboPoolPct = ocTarget.FullTurboPoolPct,
                CutoffPoolBalance = ocTarget.FullTurboPoolPct.HasValue
                    ? ocTarget.CutoffBalance ?? dto.BalanceAtIssuance
                    : null,
                Ysoc = YsocMapper.Map(ocTarget.Ysoc,
                    (dto.Tranches ?? new List<TrancheDto>()).Select(t => t.TrancheName), dto.DealName)
            };
            deal.OcTargetConfig = OcTargetFormsMapper.Apply(deal.OcTargetConfig, ocTarget,
                (dto.Tranches ?? new List<TrancheDto>()).Select(t => t.TrancheName), dto.DealName);
        }

        // Revolving / reinvesting collateral pool (graam-flows#48). Bound here;
        // the reinvestment loop that consumes it is graam-flows#49.
        deal.ReinvestmentConfig = ReinvestmentConfigMapper.Map(dto.Reinvestment, dto.DealName);

        // CLO per-level OC/IC coverage cascade (graam-flows#65).
        deal.CoverageCascade = CoverageCascadeMapper.Map(dto.UnifiedWaterfall?.CoverageCascade, dto.DealName);
        deal.IncentiveFee = IncentiveFeeMapper.Map(dto.UnifiedWaterfall?.IncentiveFee, dto.DealName);
        deal.InterestDiversion = InterestDiversionMapper.Map(
            dto.UnifiedWaterfall?.InterestDiversion, deal.ReinvestmentConfig, dto.DealName);
        deal.WritedownSize = LossStepsMapper.MapWritedownSize(dto.UnifiedWaterfall, dto.DealName);
        deal.ExcessTurboToPool = LossStepsMapper.MapExcessTurboToPool(dto.UnifiedWaterfall, dto.DealName);
        deal.WritesUp = LossStepsMapper.MapWritesUp(dto.UnifiedWaterfall, dto.DealName);

        // Build scheduled variables
        if (dto.ScheduledVariables != null && dto.ScheduledVariables.Any())
            foreach (var schedDto in dto.ScheduledVariables)
            {
                var schedVar = new ScheduledVariable
                {
                    DealName = dto.DealName,
                    ScheduleVariableName = schedDto.VariableName,
                    BeginDate = schedDto.BeginDate,
                    EndDate = schedDto.EndDate,
                    ValueNum = schedDto.Value,
                    GroupNum = schedDto.GroupNum.ToString()
                };
                deal.ScheduledVariables.Add(schedVar);
            }

        // Build expenses
        // An expense row is dated on the deal's calendar (its first note's), not a fixed monthly
        // 25th: otherwise a quarterly deal paying on the 20th reports its fees on the 25th, a date
        // no note row carries. See ExpenseCalendar.
        var expenseCalendar = GraamFlows.Waterfall.ExpenseCalendar.CalendarTranche(deal);
        if (dto.Expenses != null && dto.Expenses.Any())
            foreach (var expDto in dto.Expenses)
            {
                var expenseTranche = new GraamFlows.Waterfall.Tranche(false)
                {
                    TrancheName = expDto.ExpenseName,
                    DealName = dto.DealName,
                    OriginalBalance = 0,
                    Factor = 1.0,
                    CouponType = "Formula",
                    CouponTypeEnum = CouponType.Formula,
                    CashflowType = "Expense",
                    CashflowTypeEnum = CashflowType.Expense,
                    CouponFormula = expDto.Formula,
                    TrancheType = "Reference",
                    TrancheTypeEnum = TrancheTypeEnum.Reference,
                    ClassReference = expDto.ExpenseName,
                    PayDelay = 0,
                    Deal = deal
                };
                GraamFlows.Waterfall.ExpenseCalendar.Apply(expenseTranche, expenseCalendar);
                deal.Tranches.Add(expenseTranche);

                var expenseStructure = new DealStructure
                {
                    DealName = dto.DealName,
                    ClassGroupName = expDto.ExpenseName,
                    SubordinationOrder = 0,
                    PayFrom = "Expense",
                    GroupNum = expDto.GroupNum.ToString()
                };
                deal.DealStructures.Add(expenseStructure);
            }

        // Build exchange shares
        ExchangePenaltyValidator.Validate(dto);
        if (dto.ExchangeShares != null && dto.ExchangeShares.Any())
            foreach (var exDto in dto.ExchangeShares)
            foreach (var share in exDto.Shares)
            {
                var exchShare = new ExchShare
                {
                    DealName = dto.DealName,
                    ClassGroupName = exDto.ExchangeTranche,
                    TrancheName = share.TrancheName,
                    Quantity = share.ShareAmount,
                    PrepaymentPenalties = exDto.PrepaymentPenalties
                };
                deal.ExchShares.Add(exchShare);
            }

        deal.BalanceAtIssuance = dto.BalanceAtIssuance ?? deal.Tranches.Sum(t => t.OriginalBalance);

        // Mapped here as in the API controller: a field only one of them reads would look honoured on the other.
        GroupFirstPayDatesMapper.Apply(dto, deal);

        // Formulas are interpreted against a plain RulesHost instance; nothing is compiled.
        return deal;
    }

    /// <param name="settleDate">
    ///     the date the WAL is measured from. The CLI takes no separate settle input, so this
    ///     is the projection date — the same value the API falls back to when a caller omits
    ///     SettleDate. Passed explicitly rather than defaulted inside, so the two readers of
    ///     this DTO cannot drift on it the way reserveConfig and FirstPeriodCollateralPolicy did.
    /// </param>
    private static WaterfallResult ConvertToResult(DealCashflows dealCashflows, CollateralCashflows collateralCashflows, DateTime settleDate)
    {
        var result = new WaterfallResult
        {
            CollateralCashflows = collateralCashflows,
            Summary = new WaterfallSummaryDto
            {
                TranchesSummary = new Dictionary<string, TrancheSummaryDto>()
            }
        };

        // Convert tranche cashflows
        foreach (var trancheCf in dealCashflows.TrancheCashflows)
        {
            if (trancheCf.Key.TrancheTypeEnum == TrancheTypeEnum.Certificate)
                continue;

            var trancheName = trancheCf.Key.TrancheName;
            var cashflowList = new List<TrancheCashflowDto>();
            var period = 0;

            foreach (var cf in trancheCf.Value.Cashflows.OrderBy(c => c.Key))
            {
                period++;
                cashflowList.Add(new TrancheCashflowDto
                {
                    Period = period,
                    CashflowDate = cf.Value.CashflowDate,
                    BeginBalance = cf.Value.BeginBalance,
                    Balance = cf.Value.Balance,
                    ScheduledPrincipal = cf.Value.ScheduledPrincipal,
                    UnscheduledPrincipal = cf.Value.UnscheduledPrincipal,
                    Interest = cf.Value.Interest,
                    Coupon = cf.Value.Coupon,
                    EffectiveCoupon = cf.Value.EffectiveCoupon,
                    Expense = cf.Value.Expense,
                    ExpenseShortfall = cf.Value.ExpenseShortfall,
                    Writedown = cf.Value.Writedown,
                    CumWritedown = cf.Value.CumWritedown,
                    Factor = cf.Value.Factor,
                    CreditSupport = cf.Value.CreditSupport,
                    BeginCreditSupport = cf.Value.BeginCreditSupport,
                    InterestShortfall = cf.Value.InterestShortfall,
                    AccumInterestShortfall = cf.Value.AccumInterestShortfall,
                    InterestShortfallPayback = cf.Value.InterestShortfallPayback,
                    RedemptionInterest = cf.Value.RedemptionInterest,
                    PrepaymentPenalty = cf.Value.PrepaymentPenalty,
                    ExcessInterest = cf.Value.ExcessInterest,
                    IndexValue = cf.Value.IndexValue,
                    FloaterMargin = cf.Value.FloaterMargin,
                    AccrualDays = cf.Value.AccrualDays,
                    IsLockedOut = cf.Value.IsLockedOut
                });
            }

            result.TrancheCashflows[trancheName] = cashflowList;

            var lastCf = cashflowList.LastOrDefault();
            var (wal, balanceWal) = TrancheWal.Compute(
                cashflowList, settleDate,
                trancheCf.Key.CashflowTypeEnum == CashflowType.InterestOnly);
            result.Summary.TranchesSummary[trancheName] = new TrancheSummaryDto
            {
                Wal = wal,
                BalanceWal = balanceWal,
                NetReductionWal = TrancheWal.NetReduction(cashflowList, settleDate),
                TotalPrincipal = cashflowList.Sum(c => c.ScheduledPrincipal + c.UnscheduledPrincipal),
                TotalInterest = cashflowList.Sum(c => c.Interest),
                TotalExpense = cashflowList.Sum(c => c.Expense),
                TotalWritedown = cashflowList.Sum(c => c.Writedown),
                FinalBalance = lastCf?.Balance ?? 0,
                FinalFactor = lastCf?.Factor ?? 0
            };
        }

        result.Summary.TotalPeriods = result.TrancheCashflows.Values.FirstOrDefault()?.Count ?? 0;

        // Convert class cashflows for expense/certificate/reserve tranches
        foreach (var classCf in dealCashflows.ClassCashflows)
        {
            if (classCf.Key.CashflowTypeEnum != CashflowType.Expense &&
                classCf.Key.CashflowTypeEnum != CashflowType.Reserve &&
                classCf.Key.TrancheTypeEnum != TrancheTypeEnum.Certificate &&
                classCf.Key.TrancheTypeEnum != TrancheTypeEnum.CapFundsReserve)
                continue;

            var trancheName = classCf.Key.TrancheName;
            if (result.TrancheCashflows.ContainsKey(trancheName))
                continue;

            var cashflowList = new List<TrancheCashflowDto>();
            var period = 0;

            foreach (var cf in classCf.Value.Cashflows.OrderBy(c => c.Key))
            {
                period++;
                cashflowList.Add(new TrancheCashflowDto
                {
                    Period = period,
                    CashflowDate = cf.Value.CashflowDate,
                    BeginBalance = cf.Value.BeginBalance,
                    Balance = cf.Value.Balance,
                    ScheduledPrincipal = cf.Value.ScheduledPrincipal,
                    UnscheduledPrincipal = cf.Value.UnscheduledPrincipal,
                    Interest = cf.Value.Interest,
                    Expense = cf.Value.Expense,
                    Writedown = cf.Value.Writedown,
                    Factor = cf.Value.Factor
                });
            }

            if (cashflowList.Any() || classCf.Key.TrancheTypeEnum == TrancheTypeEnum.Certificate)
            {
                result.TrancheCashflows[trancheName] = cashflowList;

                var lastCf = cashflowList.LastOrDefault();
                var (wal, balanceWal) = TrancheWal.Compute(
                    cashflowList, settleDate,
                    classCf.Key.CashflowTypeEnum == CashflowType.InterestOnly);
                result.Summary.TranchesSummary[trancheName] = new TrancheSummaryDto
                {
                    Wal = wal,
                    BalanceWal = balanceWal,
                    NetReductionWal = TrancheWal.NetReduction(cashflowList, settleDate),
                    TotalPrincipal = cashflowList.Sum(c => c.ScheduledPrincipal + c.UnscheduledPrincipal),
                    TotalInterest = cashflowList.Sum(c => c.Interest),
                    TotalExpense = cashflowList.Sum(c => c.Expense),
                    TotalWritedown = cashflowList.Sum(c => c.Writedown),
                    FinalBalance = lastCf?.Balance ?? 0,
                    FinalFactor = lastCf?.Factor ?? 0
                };
            }
        }

        // Convert trigger results via the shared TriggerResultDtoConverter
        // helper — same period-by-date semantics as WaterfallController.
        if (dealCashflows.TriggerResults != null)
        {
            var periodByDate = TriggerResultDtoConverter.BuildPeriodByDateIndex(
                dealCashflows.TriggerResults.Select(tr => tr.CashflowDate));
            foreach (var tr in dealCashflows.TriggerResults)
            {
                result.TriggerResults.Add(TriggerResultDtoConverter.ToDto(tr, periodByDate));
            }
        }

        if (dealCashflows.EarliestTerminationDates.Any())
            result.TerminationDate = dealCashflows.EarliestTerminationDates.Values.Min();

        return result;
    }

    /// <summary>
    /// Maps tranche type strings from JSON to valid TrancheTypeEnum values
    /// </summary>
    private static string MapTrancheType(string trancheType)
    {
        return trancheType?.ToLowerInvariant() switch
        {
            "reserve" => "CapFundsReserve",
            "modeling" => "Certificate",  // Modeling tranches (CERTIFICATE, residual) should be Certificate type
            "residual" => "Certificate",  // Residual tranches are also Certificate type
            "notional" => "Reference",
            _ => trancheType ?? "Offered"
        };
    }

}
