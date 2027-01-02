using System.Diagnostics;
using System.Reflection;
using GraamFlows.Api.Logging;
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
using Microsoft.AspNetCore.Mvc;

namespace GraamFlows.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class WaterfallController : ControllerBase
{
    private readonly ILogger<WaterfallController> _logger;

    public WaterfallController(ILogger<WaterfallController> logger)
    {
        _logger = logger;
    }

    [HttpPost]
    public ActionResult<WaterfallResponse> Execute([FromBody] WaterfallRequest request)
    {
        var stopwatch = Stopwatch.StartNew();
        _logger.LogInformation("waterfall | {Deal} | {Scenario} | {Classes} classes, {Periods} collateral periods",
            RequestLog.Deal(request.Deal.DealName), RequestLog.Scenario(request.Assumptions),
            request.Deal.Tranches.Count, request.CollateralCashflows.Count);

        var validationError = ValidateRequest(request);
        if (validationError != null)
        {
            _logger.LogWarning("waterfall {Deal} refused: {ValidationError}", RequestLog.Deal(request.Deal.DealName), validationError);
            return BadRequest(new { error = validationError });
        }

        // Resolve the caller's market-rate curves HERE, where the request is still a request
        // (graam-flows#102). This path did not even have the collateral path's flat-5% floor: a
        // `marketRates` that resolved to nothing produced a MarketData whose fields were never
        // assigned, and those are bare doubles — so the index was 0.0 and a floating note priced
        // at its margin alone, under a 200.
        var marketRates = MarketRateResolver.Resolve(request.MarketRates);
        if (marketRates.Error != null)
        {
            _logger.LogWarning("waterfall {Deal} refused: {ValidationError}", RequestLog.Deal(request.Deal.DealName), marketRates.Error);
            return BadRequest(new { error = marketRates.Error });
        }

        try
        {
            var response = Run(request, marketRates, tree: null);

            stopwatch.Stop();
            var totalTrancheCashflows = response.TrancheCashflows.Values.Sum(cfs => cfs.Count);
            _logger.LogInformation("waterfall {Deal} done in {ElapsedMs:N0} ms, {Cashflows:N0} cashflows ({Classes} classes)",
                RequestLog.Deal(request.Deal.DealName), stopwatch.ElapsedMilliseconds, totalTrancheCashflows,
                response.TrancheCashflows.Count);

            return Ok(response);
        }
        catch (RulesCompilationException ex)
        {
            // Actionable deal-authoring error (malformed rule/trigger/coupon formula).
            // Return the clean message without a stack trace so the caller can fix the deal directly.
            stopwatch.Stop();
            _logger.LogWarning("waterfall {Deal} refused (rules compilation): {Message}", RequestLog.Deal(request.Deal.DealName), ex.Message);
            return BadRequest(new { error = ex.Message });
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            _logger.LogError(ex, "waterfall {Deal} failed after {ElapsedMs:N0} ms", RequestLog.Deal(request.Deal.DealName), stopwatch.ElapsedMilliseconds);
            var reported = Unwrap(ex);
            return BadRequest(new { error = reported.Message, stackTrace = reported.StackTrace });
        }
    }

    /// <summary>
    ///     Build the deal, distribute the collateral and say what was paid. A deal whose groups hold
    ///     classes of other deals (<see cref="GroupWaterfallDto.Underlying" />) has each child run here
    ///     first, one level down, and its groups paid from the held fraction of the child's classes; a
    ///     deal that states none distributes the request's collateral as it came.
    /// </summary>
    /// <param name="tree">the underlying tree this deal is in; null for a request's own deal, whose tree is checked here.</param>
    private WaterfallResponse Run(WaterfallRequest request, MarketRateResolution marketRates, UnderlyingWaterfall.Tree? tree)
    {
        var underlying = UnderlyingWaterfall.States(request.Deal)
            ? UnderlyingWaterfall.Resolve(request, tree ?? UnderlyingWaterfall.Tree.Top(request), RunChild)
            : null;
        var collateralDtos = underlying?.Collateral ?? request.CollateralCashflows;

        // Build deal from DTO, applying factors if provided
        var deal = BuildDeal(request.Deal, request.ProjectionDate, request.Factors);
        if (request.ReportCashLedger == true && deal is Deal ledgerDeal)
            ledgerDeal.ReportCashLedger = true;

        // Convert collateral cashflows
        var collateralCashflows = ConvertCollateralCashflows(collateralDtos);

        // Create rate provider
        var rateProvider = BuildRateProvider(marketRates);

        // Create assumptions. The first parameter of CreateConstAssumptions is the SETTLE
        // date, and this passed ProjectionDate for it unconditionally — the two are
        // different quantities and callers already distinguish them (see
        // WaterfallRequest.SettleDate). Falls back to ProjectionDate when the caller does
        // not say, which is exactly what happened before, so a request that omits it is
        // byte-for-byte unchanged.
        var anchorAbsT = DateUtil.CalcAbsT(request.ProjectionDate);
        var settleDate = request.SettleDate ?? request.ProjectionDate;
        var assumps = DealLevelAssumptions.CreateConstAssumptions(settleDate, anchorAbsT, 0, 0, 0);

        // Add trigger forecasts if provided
        if (request.TriggerForecasts != null)
            foreach (var tf in request.TriggerForecasts)
                assumps.AddTriggerForecast(tf.TriggerName, tf.GroupNum.ToString(), tf.AlwaysTrigger);

        // Get waterfall engine
        var waterfallEngine = WaterfallFactory.GetWaterfall(deal.CashflowEngine);

        // Execute waterfall
        var firstProjDate = collateralCashflows.PeriodCashflows.FirstOrDefault()?.CashflowDate ??
                            request.ProjectionDate;
        // Revolving-pool reinvestment over HTTP (graam-flows#62; harmony #4501).
        // BuildDeal already mapped + VALIDATED deal.reinvestment, but until now the
        // loop only ran on the CLI path (WaterfallRunner -> CfCore instance) — the
        // API accepted the config and then never consumed it, so ON and OFF produced
        // byte-identical waterfalls. Compose exactly as CfCore.GenerateAssetCashflows
        // does: cohort cashflows from the posted base pool, appended before the
        // waterfall distributes. Additive — no config, no change.
        IList<ReinvestmentPurchase> purchases = new List<ReinvestmentPurchase>();
        ReinvestmentAssumptionResolutionDto? reinvestResolution = null;
        DealCashflows? reinvestedWaterfall = null;
        if (deal.ReinvestmentConfig is { } reinvestCfg && reinvestCfg.Templates.Count > 0)
        {
            var basePool = collateralCashflows.PeriodCashflows.ToList();

            // graam-harmony#5577. `assumps` above is a ZEROED placeholder: this endpoint
            // receives already-projected collateral, so it never needed prepay/default
            // assumptions and CreateConstAssumptions(..., 0, 0, 0) was enough for trigger
            // forecasts and the settle date. Reinvestment then reused it, and every bought
            // cohort ran at CPR 0 / CDR 0 / severity 0 — measured on a live CLO: 71
            // consecutive post-window periods with zero prepayments on a 20-CPR pool.
            //
            // Project cohorts on the assumptions the caller actually ran, when it says so.
            // A caller that sends none keeps the old behaviour, and the response says which
            // of the two happened rather than leaving it to be assumed.
            var reinvestAssumps = request.Assumptions is { } adto
                ? AssumptionsFactory.CreateAssumptions(request.ProjectionDate, anchorAbsT, adto)
                : assumps;
            reinvestResolution = new ReinvestmentAssumptionResolutionDto
            {
                Source = request.Assumptions is null ? "zeroed" : "supplied",
                Detail = request.Assumptions is null
                    ? "The request carried no `assumptions`, so collateral bought by the "
                      + "reinvestment loop was projected at CPR 0 / CDR 0 / severity 0 — it "
                      + "never prepays and never defaults. Send `assumptions` to project "
                      + "bought cohorts on the same basis as the posted pool."
                    : "Collateral bought by the reinvestment loop was projected on the "
                      + "request's own `assumptions`, the same basis as the posted pool."
            };

            // Reinvestment + waterfall, to a fixed point when the deal carries an interest
            // diversion test (its cure buys collateral); one pass otherwise.
            var run = CfCore.RunReinvestingWaterfall(
                deal, collateralCashflows, reinvestCfg, firstProjDate, reinvestAssumps, rateProvider,
                cc => WaterfallFactory.GetWaterfall(deal.CashflowEngine)
                    .Waterfall(deal, rateProvider, firstProjDate, cc, assumps, new TrancheAllocator()));
            collateralCashflows = run.Collateral;
            purchases = run.Purchases;
            reinvestedWaterfall = run.Waterfall;
        }

        var dealCashflows = reinvestedWaterfall ?? waterfallEngine.Waterfall(deal, rateProvider, firstProjDate,
            collateralCashflows, assumps, new TrancheAllocator());

        // Convert to response
        var response = ConvertToResponse(dealCashflows, settleDate);
        if (dealCashflows.CashLedger is { } cashLedger)
            response.CashLedger = new CashLedgerDto
            {
                Collected = cashLedger.Collected,
                LeftInterest = cashLedger.LeftInterest,
                LeftPrincipal = cashLedger.LeftPrincipal,
                Overdrawn = cashLedger.Overdrawn,
                PeriodsLeft = cashLedger.PeriodsLeft,
                Steps = cashLedger.Steps.Select(s => new CashLedgerStepDto
                {
                    Step = s.Key, Periods = s.Value.Periods, Taken = s.Value.Taken, Paid = s.Value.Paid,
                    TakenNotPaid = s.Value.TakenNotPaid, PaidNotTaken = s.Value.PaidNotTaken,
                    PeriodsOff = s.Value.PeriodsOff, FirstPeriodOff = s.Value.FirstPeriodOff,
                    LargestGap = s.Value.LargestGap, PaidPastBalance = s.Value.PaidPastBalance,
                    Overdrew = s.Value.Overdrew
                }).ToList()
            };

        // Say what the run priced its floating indices on — see CalcCollateralController for
        // why this is on every successful response rather than only the degraded ones.
        response.MarketRateResolution = marketRates.Describe();

        // Say what the reinvestment loop projected BOUGHT collateral on (graam-harmony#5577).
        // Null on a run that does not reinvest — there is nothing to disclose.
        response.ReinvestmentAssumptionResolution = reinvestResolution;

        // What the interest diversion test diverted, whenever the deal carries one.
        if (deal.InterestDiversion != null)
            response.InterestDiversions = dealCashflows.InterestDiversions.Select(d => new InterestDiversionResultDto
            {
                Date = d.Date, RatioPct = d.RatioPct, CureCash = d.CureCash, Diverted = d.Diverted
            }).ToList();

        // Opt-in: the collateral the waterfall actually distributed. With reinvestment this
        // is the posted pool merged with the bought collateral — principal NET of purchases,
        // later interest/principal/losses including the bought assets — plus the purchase
        // record, which is the only place the act of buying is visible.
        if (request.IncludeCollateralCashflows)
        {
            response.CollateralCashflows = CollateralCashflowMapper.ToDtos(
                collateralCashflows.PeriodCashflows
                    .OrderBy(c => c.CashflowDate)
                    .ThenBy(c => c.GroupNum, StringComparer.Ordinal));
            response.AssetReinvestment = purchases.Select(ReinvestmentPurchaseDto.From).ToList();
        }

        response.UnderlyingCashflows = underlying?.Underlying;
        response.UnderlyingDeals = underlying?.Deals;

        // Classes priced off the run's own rows, before the output leaves any of them off.
        if (request.Pricing is { Count: > 0 } pricing)
            response.Pricing = pricing
                .Select(p => WaterfallPricing.Price(p, response.TrancheCashflows, settleDate))
                .ToList();
        ApplyOutput(response, request.Output);
        return response;
    }

    /// <summary>
    ///     Leave off the response what <see cref="WaterfallRequest.Output" /> says to. Each part it does not
    ///     name is carried as before.
    /// </summary>
    internal static void ApplyOutput(WaterfallResponse response, WaterfallOutputDto? output)
    {
        if (output == null)
            return;
        if (output.TrancheCashflows is { } keep)
        {
            var wanted = new HashSet<string>(keep, StringComparer.Ordinal);
            response.TrancheRowCounts = response.TrancheCashflows.ToDictionary(kv => kv.Key, kv => kv.Value.Count);
            response.TrancheCashflows = response.TrancheCashflows
                .Where(kv => wanted.Contains(kv.Key))
                .ToDictionary(kv => kv.Key, kv => kv.Value);
        }
        if (output.Summary == false)
            response.Summary = null;
        if (output.UnderlyingDeals == false)
            response.UnderlyingDeals = null;
        if (output.UnderlyingCashflows == false)
            response.UnderlyingCashflows = null;
    }

    /// <summary>A child deal's run, one level down an underlying chain: validated as a request is, then <see cref="Run" />.</summary>
    private WaterfallResponse RunChild(WaterfallRequest child, UnderlyingWaterfall.Tree tree)
    {
        var error = ValidateRequest(child);
        if (error != null)
            throw new InvalidOperationException(error);
        var marketRates = MarketRateResolver.Resolve(child.MarketRates);
        if (marketRates.Error != null)
            throw new InvalidOperationException(marketRates.Error);
        return Run(child, marketRates, tree);
    }

    /// <summary>
    ///     The exception a caller can act on. The interpreter dispatches a formula's finance
    ///     functions to RulesHost by reflection and re-throws their real exception directly, but a
    ///     call that still surfaces as a TargetInvocationException (whose own message is the useless
    ///     "Exception has been thrown by the target of an invocation.") is unwrapped here so the
    ///     caller sees the deal-authoring guard that actually fired.
    /// </summary>
    public static Exception Unwrap(Exception ex)
    {
        while (ex is TargetInvocationException { InnerException: not null } wrapper)
            ex = wrapper.InnerException;
        return ex;
    }

    private static IDeal BuildDeal(DealDto dto, DateTime factorDate, Dictionary<string, FactorEntry>? factors = null)
    {
        var deal = new Deal(dto.DealName, factorDate);
        deal.CashflowEngine = dto.WaterfallType;
        deal.InterestTreatment = dto.InterestTreatment ?? "Guaranteed";
        // Null keeps the derived boundary and ALIGNS, which is what the engine has done
        // since #2748 — so an existing request is unchanged, including the re-dating.
        // Stating Fold or Drop is what turns the re-dating off.
        deal.CollateralAccrualStartDate = dto.CollateralAccrualStartDate;
        deal.FirstPeriodCollateralPolicy = dto.FirstPeriodCollateralPolicy;
        // Force the parse HERE. The enum is otherwise only read inside the pre-boundary
        // branch, so a typo threw on a deal that happens to have a stub and ran silently
        // on one that does not — the same string rejected or accepted depending on the
        // collateral. Reading it at build makes the rejection a property of the request.
        _ = deal.FirstPeriodCollateralPolicyEnum;

        // Handle alias: use ClassGroups if DealStructures is null
        var dealStructures = dto.DealStructures ?? dto.ClassGroups;
        UnifiedWaterfallBuilder.RefuseUnreadPayFrom(dto.Tranches, dto.UnifiedWaterfall,
            dealStructures != null && dealStructures.Any());
        // Handle alias: use Variables if DealVariables is null
        var dealVariables = dto.DealVariables ?? dto.Variables;

        // Build tranches
        foreach (var trancheDto in dto.Tranches)
        {
            // Determine factor: Factors dictionary overrides trancheDto.Factor if provided
            var effectiveFactor = trancheDto.Factor;
            var effectiveOriginalBalance = trancheDto.OriginalBalance;

            if (factors != null && factors.TryGetValue(trancheDto.TrancheName, out var factorEntry))
            {
                if (factorEntry.Balance.HasValue)
                {
                    // For OC/Modeling tranches: use explicit balance, set factor to 1
                    effectiveOriginalBalance = factorEntry.Balance.Value;
                    effectiveFactor = 1.0;
                }
                else if (factorEntry.Factor.HasValue)
                {
                    // Factors dictionary overrides tranche-level factor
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
                FloaterIndex = trancheDto.FloaterIndex,
                ResetSlope = trancheDto.ResetSlope ?? 0,
                Cap = trancheDto.Cap,
                Floor = trancheDto.Floor,
                PayFrequency = trancheDto.PayFrequency,
                PayDelay = trancheDto.PayDelay,
                PayDay = trancheDto.PayDay,
                DayCount = trancheDto.DayCount,
                BusinessDayConvention = trancheDto.BusinessDayConvention,
                CashflowType = trancheDto.CashflowType,
                VerticalInterest = trancheDto.VerticalInterest,
                TrancheType = trancheDto.TrancheType,
                ClassReference = trancheDto.ClassReference ?? trancheDto.TrancheName,
                FirstPayDate = trancheDto.FirstPayDate ?? factorDate,
                StatedMaturityDate = trancheDto.StatedMaturityDate ?? trancheDto.LegalMaturityDate ?? factorDate.AddYears(10),
                LegalMaturityDate = trancheDto.LegalMaturityDate ?? trancheDto.StatedMaturityDate?.AddYears(2) ?? factorDate.AddYears(12),
                // FirstSettleDate determines first-period accrual start.
                // Priority: tranche FirstSettleDate > deal ClosingDate > FirstPayDate - 1 month
                //           > factorDate
                // A class states its own DATED DATE when the document dates it before closing —
                // the first Accrual Period then runs from that date and the buyer settles with
                // accrued interest. Absent, the derivation is exactly what it always was.
                StatesAccrualStart = trancheDto.FirstSettleDate != null,
                FirstSettleDate = trancheDto.FirstSettleDate
                    ?? dto.ClosingDate
                    ?? (trancheDto.FirstPayDate.HasValue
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

        // Build deal structures (supports classGroups alias)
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
                    NotionalReference = dsDto.NotionalReference,
                    NotionalWeights = dsDto.NotionalWeights,
                    NotionalEndDate = dsDto.NotionalEndDate,
                    NotionalSlice = dsDto.NotionalSlice?.ToSlice()
                };
                deal.DealStructures.Add(ds);
            }
        else
            // Auto-generate deal structures from tranches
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

        // Build pay rules - either from structured waterfall or direct DSL
        var payRuleDtos = dto.PayRules ?? new List<PayRuleDto>();

        // If structured waterfall is provided, generate PayRules from it
        if (dto.Waterfall != null)
        {
            var generatedRules = WaterfallBuilder.BuildPayRules(dto.Waterfall);
            payRuleDtos = payRuleDtos.Concat(generatedRules).ToList();
        }

        // If unified waterfall is provided, auto-generate DealStructures and PayRules
        if (dto.UnifiedWaterfall != null)
        {
            // Validate required steps
            UnifiedWaterfallBuilder.ValidateSteps(dto.UnifiedWaterfall, dto.DealName);
            deal.DeclaresReserveDeposit = UnifiedWaterfallBuilder.DeclaresReserveDeposit(dto.UnifiedWaterfall);

            // Determine waterfall type: ComposableStructure if explicitly set or ExecutionOrder provided
            if (dto.WaterfallType == "ComposableStructure" || dto.UnifiedWaterfall.ExecutionOrder != null)
            {
                deal.CashflowEngine = "ComposableStructure";
                deal.WaterfallType = "ComposableStructure";
                // Only set ExecutionOrder if explicitly provided (engine uses default if null/empty)
                if (dto.UnifiedWaterfall.ExecutionOrder != null && dto.UnifiedWaterfall.ExecutionOrder.Any())
                    deal.ExecutionOrder = dto.UnifiedWaterfall.ExecutionOrder;

                // Set waterfall order (interleaving mode)
                if (!string.IsNullOrEmpty(dto.UnifiedWaterfall.WaterfallOrder))
                {
                    deal.WaterfallOrder = dto.UnifiedWaterfall.WaterfallOrder.ToLowerInvariant() switch
                    {
                        "interestfirst" => WaterfallOrderEnum.InterestFirst,
                        "principalfirst" => WaterfallOrderEnum.PrincipalFirst,
                        _ => WaterfallOrderEnum.Standard
                    };
                }
            }
            else
            {
                // Default to UnifiedStructure for backward compatibility
                deal.CashflowEngine = "UnifiedStructure";
            }

            UnifiedWaterfallBuilder.ValidateGroups(dto.UnifiedWaterfall, dto.DealName,
                deal.CashflowEngine == "ComposableStructure");
            UnifiedWaterfallBuilder.ValidatePenaltyPeriods(dto);
            deal.AccretingPassThroughs = UnifiedWaterfallBuilder.AccretingPassThroughs(dto.UnifiedWaterfall,
                dto.Tranches.Select(t => t.TrancheName), dto.DealName, deal.CashflowEngine == "ComposableStructure");
            if (dto.UnifiedWaterfall.Groups is { Count: > 0 } && dealStructures != null && dealStructures.Any())
                throw new InvalidOperationException(
                    $"Deal {dto.DealName}: the unified waterfall states collateral groups and the request " +
                    "states its deal structures itself. A group's classes are the ones its steps name: " +
                    "leave the deal structures out.");

            // Auto-generate DealStructures from tranches + writedown order
            // If no explicit structures provided, clear auto-generated ones and regenerate correctly
            if (dealStructures == null || !dealStructures.Any())
            {
                deal.DealStructures.Clear(); // Clear auto-generated from tranches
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
                        NotionalReference = dsDto.NotionalReference,
                        NotionalWeights = dsDto.NotionalWeights,
                        NotionalEndDate = dsDto.NotionalEndDate,
                        NotionalSlice = dsDto.NotionalSlice?.ToSlice()
                    };
                    deal.DealStructures.Add(ds);
                }
            }

            // Generate PayRules from unified waterfall
            var unifiedRules = UnifiedWaterfallBuilder.BuildPayRules(dto.UnifiedWaterfall);
            payRuleDtos = payRuleDtos.Concat(unifiedRules).ToList();

            // Each other collateral group's steps, as its own rules (GROUP_n).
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

        // Build deal variables (supports variables alias)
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

        // Set OC target config directly on deal (if EXCESS_TURBO step has ocTarget)
        var ocTarget = dto.UnifiedWaterfall?.Steps
            .FirstOrDefault(s => s.Type.Equals("EXCESS_TURBO", StringComparison.OrdinalIgnoreCase))?.OcTarget;
        if (ocTarget != null)
        {
            // Calculate floor amount if not provided directly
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

        // Residual-class fee above a hurdle IRR (a CLO incentive management fee).
        deal.IncentiveFee = IncentiveFeeMapper.Map(dto.UnifiedWaterfall?.IncentiveFee, dto.DealName);

        // Reinvestment-period interest diversion test; needs the reinvestment config above.
        deal.InterestDiversion = InterestDiversionMapper.Map(
            dto.UnifiedWaterfall?.InterestDiversion, deal.ReinvestmentConfig, dto.DealName);

        // Expenses the Priority of Payments pays after the notes' interest (a CLO's subordinated fee).
        deal.ExpensesAfterInterest = ExpensesAfterInterestMapper.Map(
            dto.UnifiedWaterfall?.ExpensesAfterInterest, dto.Expenses, dto.DealName);
        deal.ExpensesFromPrincipal = ExpensesAfterInterestMapper.MapFromPrincipal(
            dto.UnifiedWaterfall?.ExpensesFromPrincipal, dto.Expenses, deal.ExpensesAfterInterest, dto.DealName);
        deal.WriteNotesDownToPool = dto.UnifiedWaterfall?.WriteNotesDownToPool ?? false;
        deal.LossesRealizedOnLiquidation = dto.UnifiedWaterfall?.LossesRealizedOnLiquidation ?? false;
        deal.WritedownSize = LossStepsMapper.MapWritedownSize(dto.UnifiedWaterfall, dto.DealName);
        deal.ExcessTurboToPool = LossStepsMapper.MapExcessTurboToPool(dto.UnifiedWaterfall, dto.DealName);
        deal.WritesUp = LossStepsMapper.MapWritesUp(dto.UnifiedWaterfall, dto.DealName);
        deal.PrincipalAfterNotes = ExpensesAfterInterestMapper.MapPrincipalAfterNotes(
            dto.UnifiedWaterfall?.PrincipalAfterNotes, deal.ExpensesAfterInterest,
            deal.Tranches.Select(t => t.TrancheName), dto.DealName);
        deal.InterestFromPrincipal = ExpensesAfterInterestMapper.MapInterestFromPrincipal(
            dto.UnifiedWaterfall?.InterestFromPrincipal, deal.Tranches.Select(t => t.TrancheName), dto.DealName);
        deal.DeferrableNotes = ExpensesAfterInterestMapper.MapDeferrableNotes(
            dto.UnifiedWaterfall?.DeferrableNotes, deal.Tranches.Select(t => t.TrancheName), dto.DealName);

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

        // Build expenses as tranches with CashflowType=Expense
        // An expense row is dated on the deal's calendar (its first note's), not a fixed monthly
        // 25th: otherwise a quarterly deal paying on the 20th reports its fees on the 25th, a date
        // no note row carries. See ExpenseCalendar.
        var expenseCalendar = GraamFlows.Waterfall.ExpenseCalendar.CalendarTranche(deal);
        if (dto.Expenses != null && dto.Expenses.Any())
            foreach (var expDto in dto.Expenses)
            {
                // Use Core Tranche which has settable enum properties (vs Domain.Tranche with computed)
                var expenseTranche = new GraamFlows.Waterfall.Tranche(false)
                {
                    TrancheName = expDto.ExpenseName,
                    DealName = dto.DealName,
                    OriginalBalance = 0,
                    Factor = 1.0,
                    CouponType = "Formula",
                    CouponTypeEnum = CouponType.Formula, // Required for formula compilation
                    CashflowType = "Expense",
                    CashflowTypeEnum = CashflowType.Expense, // Required for proper filtering
                    CouponFormula = expDto.Formula,
                    TrancheType = "Reference",
                    TrancheTypeEnum = TrancheTypeEnum.Reference,
                    ClassReference = expDto.ExpenseName,
                    PayDelay = 0,
                    Deal = deal
                };
                GraamFlows.Waterfall.ExpenseCalendar.Apply(expenseTranche, expenseCalendar);
                deal.Tranches.Add(expenseTranche);

                // Create DealStructure with PayFrom=Expense so it's picked up by ExpenseClasses
                var expenseStructure = new DealStructure
                {
                    DealName = dto.DealName,
                    ClassGroupName = expDto.ExpenseName,
                    SubordinationOrder = 0, // Expenses paid first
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

        // Calculate balance at issuance (use provided value or sum from tranches)
        deal.BalanceAtIssuance = dto.BalanceAtIssuance ?? deal.Tranches.Sum(t => t.OriginalBalance);

        // Groups that start in their own months; reads the classes, structures and expenses built above.
        GroupFirstPayDatesMapper.Apply(dto, deal);

        // Formulas are interpreted against a plain RulesHost instance; nothing is compiled.
        return deal;
    }

    /// <summary>
    /// Validates a waterfall request before it reaches the engine. Returns a human-readable
    /// error string if the request is malformed, or null if it is well-formed. This keeps bad
    /// input from producing a hard crash or silently garbage cashflows inside the engine.
    /// </summary>
    private static string? ValidateRequest(WaterfallRequest request)
    {
        if (request.CollateralCashflows == null || request.CollateralCashflows.Count == 0)
            return "No collateral cashflows supplied.";

        if (request.Deal?.Tranches == null || request.Deal.Tranches.Count == 0)
            return "Deal has no tranches.";

        // `assumptions` here only projects reinvested cohorts. A dollar loss is a pool-level amount
        // spread over the posted pool's defaults; it has no meaning for collateral bought later.
        if (AssumptionsFactory.IsLossAmount(request.Assumptions?.SeverityType))
            return "assumptions.severityType = \"LossAmount\" is not supported on /api/waterfall: its assumptions " +
                   "project reinvested collateral, and a pool's dollar loss cannot be spread over cohorts bought " +
                   "later. Send severity as a percentage (severityType \"Pct\") for reinvestment.";

        for (var i = 0; i < request.CollateralCashflows.Count; i++)
        {
            var cf = request.CollateralCashflows[i];
            var bad = FirstNonFinite(
                ("ScheduledPrincipal", cf.ScheduledPrincipal),
                ("UnscheduledPrincipal", cf.UnscheduledPrincipal),
                ("DefaultedPrincipal", cf.DefaultedPrincipal),
                ("RecoveryPrincipal", cf.RecoveryPrincipal),
                ("BeginBalance", cf.BeginBalance),
                ("Balance", cf.Balance),
                ("Interest", cf.Interest),
                ("NetInterest", cf.NetInterest),
                ("ForbearanceLiquidated", cf.ForbearanceLiquidated),
                ("ForbearanceRecovery", cf.ForbearanceRecovery),
                ("ForbearanceUnscheduled", cf.ForbearanceUnscheduled));
            if (bad != null)
                // Backstop, not the front line: /api/calccollateral now rejects the
                // out-of-range assumption that produces non-finite collateral
                // (graam-harmony #4476). If one still reaches here, name the class of
                // cause — the reader is looking at a waterfall error for a mistake
                // made one service call earlier, in the collateral projection.
                return $"Collateral cashflow at index {i} ({cf.CashflowDate:yyyy-MM-dd}) has a non-finite {bad} value. " +
                       "Non-finite collateral almost always means an out-of-range assumption produced it upstream — " +
                       "check that CPR, CDR and severity are percentages between 0 and 100 (6, not 1000) and re-run " +
                       "the collateral projection.";
        }

        foreach (var tranche in request.Deal.Tranches)
        {
            var bad = FirstNonFinite(
                ("OriginalBalance", tranche.OriginalBalance),
                ("Factor", tranche.Factor));
            if (bad != null)
                return $"Tranche '{tranche.TrancheName}' has a non-finite {bad} value.";
        }

        return null;
    }

    private static string? FirstNonFinite(params (string Name, double Value)[] fields)
    {
        foreach (var (name, value) in fields)
            if (double.IsNaN(value) || double.IsInfinity(value))
                return name;
        return null;
    }

    private static CollateralCashflows ConvertCollateralCashflows(List<PeriodCashflowDto> dtos)
    {
        var periodCashflows = new List<PeriodCashflows>();

        foreach (var dto in dtos)
        {
            var cf = new PeriodCashflows
            {
                CashflowDate = dto.CashflowDate,
                GroupNum = dto.GroupNum,
                BeginBalance = dto.BeginBalance,
                Balance = dto.Balance,
                ScheduledPrincipal = dto.ScheduledPrincipal,
                UnscheduledPrincipal = dto.UnscheduledPrincipal,
                Interest = dto.Interest,
                NetInterest = dto.NetInterest,
                ServiceFee = dto.ServiceFee,
                InterestWithheld = dto.InterestWithheld,
                AccruedInterest = dto.AccruedInterest,
                DefaultedPrincipal = dto.DefaultedPrincipal,
                RecoveryPrincipal = dto.RecoveryPrincipal,
                // What was liquidated, as the stream states it (/api/CalcCollateral returns it). A
                // stream that does not state it is read as liquidated in the period it defaulted.
                PendingLiquidationChange = dto.DefaultedPrincipal - (dto.LiquidatedPrincipal ?? dto.DefaultedPrincipal),
                CollateralLoss = dto.CollateralLoss,
                DelinqBalance = dto.DelinqBalance,
                ForbearanceRecovery = dto.ForbearanceRecovery,
                ForbearanceLiquidated = dto.ForbearanceLiquidated,
                ForbearanceUnscheduled = dto.ForbearanceUnscheduled,
                WAC = dto.Wac,
                // Carried, never derived. Net WAC is a property of the collateral the CALLER
                // states, and dropping it here dropped it for good: the
                // `CollateralCashflows(IList<PeriodCashflows>)` ctor only stores the list — the
                // `NetInterest * 1200 / BeginBalance` recompute lives in AddAssetCashflow /
                // AddPeriodCashflow, neither of which runs on this path — so the collateral the
                // waterfall returns reported a Net WAC of 0 on every period.
                //
                // Deriving it here instead was tried and rejected. It does not rescue the caller
                // it would be for (a stream predating `netWac` usually predates `netInterest`
                // too, and degrades to the same zero); it manufactures a confident wrong number
                // for a caller who sets `NetInterest = Interest`, reporting a net WAC that is net
                // of nothing where the column used to be honestly blank; and deriving one of the
                // pair while carrying the other yields rows with net WAC above gross WAC. Every
                // other site derives the two together (CollateralCashflows.cs:73-74, :114-115,
                // CashflowResultArrays.cs:97-98) — a fourth, half-copy of that formula does not
                // belong in a controller.
                NetWac = dto.NetWac,
                // EffectiveWac is deliberately NOT carried. It is defined as what the structure
                // stamped during the run, and the write-back (ComposableStructure.cs:189) does
                // not reach every period the mapper serializes — so carrying an inbound value
                // makes the untouched periods report the CALLER's number under a label that says
                // the run produced it, with no way to tell them apart. It is 0 on
                // /api/CalcCollateral anyway, so carrying buys nothing and costs that.
                WAM = dto.Wam,
                WALA = dto.Wala,
                VPR = dto.Vpr,
                CDR = dto.Cdr,
                SEV = dto.Sev,
                DQ = dto.Dq,
                CumDefaultedPrincipal = dto.CumDefaultedPrincipal,
                CumCollateralLoss = dto.CumCollateralLoss,
                ModificationLoss = dto.ModificationLoss,
                PrepaymentPenalty = dto.PrepaymentPenalty
            };
            if (dto.Notional == true)
            {
                if (string.IsNullOrEmpty(dto.Subgroup))
                    throw new InvalidOperationException(
                        $"Group {dto.GroupNum}'s collateral row of {dto.CashflowDate:yyyy-MM-dd} is a notional and states no " +
                        "subgroup: a held notional is a subgroup of its group.");
                if (dto.ScheduledPrincipal != 0 || dto.UnscheduledPrincipal != 0 || dto.RecoveryPrincipal != 0)
                    throw new InvalidOperationException(
                        $"Group {dto.GroupNum}'s subgroup {dto.Subgroup} row of {dto.CashflowDate:yyyy-MM-dd} is a notional " +
                        "and states principal: a notional pays none.");
            }

            // What the subgroup's net WAC is struck on: an accreting asset's interest is all in accruedInterest.
            var netInterest = dto.AccruedInterest ?? dto.NetInterest;
            if (!string.IsNullOrEmpty(dto.Subgroup))
                cf.Subgroups = new Dictionary<string, SubgroupPrincipal>
                {
                    [dto.Subgroup] = dto.Notional == true
                        // Held interest-only classes: the subgroup's balance is their notional, and it falls by
                        // what the notional falls by, which is no principal paid.
                        ? new SubgroupPrincipal
                        {
                            BeginBalance = dto.BeginBalance, Unscheduled = Math.Max(0, dto.BeginBalance - dto.Balance),
                            NetInterest = netInterest, PrepaymentPenalty = dto.PrepaymentPenalty, Notional = true
                        }
                        : new SubgroupPrincipal
                        {
                            Scheduled = dto.ScheduledPrincipal,
                            Unscheduled = dto.UnscheduledPrincipal,
                            Recovery = dto.RecoveryPrincipal,
                            BeginBalance = dto.BeginBalance,
                            Loss = dto.CollateralLoss,
                            NetInterest = netInterest,
                            PrepaymentPenalty = dto.PrepaymentPenalty
                        }
                };
            periodCashflows.Add(cf);
        }

        // Collateral stated by subgroup: each group's subgroup rows for a date are one period of
        // that group, with each subgroup's principal kept beside the total.
        if (dtos.Any(d => !string.IsNullOrEmpty(d.Subgroup)))
        {
            var merged = new CollateralCashflows(false);
            foreach (var cf in periodCashflows)
                merged.AddPeriodCashflow(cf);
            var stated = dtos.Where(d => !string.IsNullOrEmpty(d.Subgroup))
                .GroupBy(d => d.GroupNum)
                .ToDictionary(g => g.Key, g => (IReadOnlySet<string>)g.Select(d => d.Subgroup!).ToHashSet());
            foreach (var cf in merged.PeriodCashflows)
                cf.StatedSubgroups = stated.TryGetValue(cf.GroupNum, out var subs) ? subs : null;
            return merged;
        }

        return new CollateralCashflows(periodCashflows);
    }

    /// <summary>
    ///     Build the rate provider from the already-resolved curves. A request that supplied no
    ///     curves at all prices on the legacy flat rate, unchanged; a request that supplied curves
    ///     and landed none never reaches here — <see cref="Execute"/> rejects it (graam-flows#102).
    ///     A request that supplied some curves prices on those only: a read of any other index is
    ///     refused (<see cref="SuppliedCurvesRateProvider" />).
    ///
    ///     The index-to-field mapping lives on <see cref="MarketData"/> itself. The copy that used
    ///     to live here had no case for nine of the nineteen swap tenors and no <c>default</c>, so
    ///     a correctly-spelled Swap7Y parsed, hit no unknown-name path, and was dropped to 0.0.
    /// </summary>
    private static IRateProvider BuildRateProvider(MarketRateResolution marketRates)
    {
        if (marketRates.Error != null)
            throw new InvalidOperationException(marketRates.Error);

        if (marketRates.UsesAssumedRate)
            return new ConstantRateProvider(MarketRateResolver.AssumedFlatRate);

        // This provider is flat in time, so each curve contributes one number: the
        // shortest-offset point, as its spot rate. Every curve here is guaranteed to have at
        // least one point of at least [offset, rate].
        var marketData = new MarketData();
        foreach (var (inst, points) in marketRates.Curves)
        {
            var spotPoint = points.OrderBy(p => p[0]).First();
            marketData.SetValueForIndex(inst, spotPoint[1]);
        }

        // Only the curves supplied: a read of an index the request sent none for refuses the run,
        // naming it, where it used to price at 0.0 under a 200.
        return new SuppliedCurvesRateProvider(new ConstantRateProvider(marketData), marketRates.Curves.Keys);
    }

    /// <param name="settleDate">
    ///     the caller's settle date (request.SettleDate ?? request.ProjectionDate). Required
    ///     rather than defaulted here: <c>WeightedAverageLife()</c> drops cashflows before it,
    ///     so a default would silently answer a different question than the caller asked.
    /// </param>
    private static WaterfallResponse ConvertToResponse(DealCashflows dealCashflows, DateTime settleDate)
    {
        var response = new WaterfallResponse
        {
            TrancheCashflows = new Dictionary<string, List<TrancheCashflowDto>>(),
            TriggerResults = new List<TriggerResultDto>(),
            Summary = new WaterfallSummaryDto
            {
                TranchesSummary = new Dictionary<string, TrancheSummaryDto>()
            }
        };

        // Convert tranche cashflows (skip Certificate tranches - they're processed from ClassCashflows)
        foreach (var trancheCf in dealCashflows.TrancheCashflows)
        {
            // Certificate tranches track balance in ClassCashflows, not TrancheCashflows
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
                    ModificationLoss = cf.Value.ModificationLoss,
                    ModificationWritedown = cf.Value.ModificationWritedown,
                    CapitalizedInterest = cf.Value.CapitalizedInterest,
                    RedemptionInterest = cf.Value.RedemptionInterest,
                    PrepaymentPenalty = cf.Value.PrepaymentPenalty,
                    Factor = cf.Value.Factor,
                    CreditSupport = cf.Value.CreditSupport,
                    BeginCreditSupport = cf.Value.BeginCreditSupport,
                    InterestShortfall = cf.Value.InterestShortfall,
                    AccumInterestShortfall = cf.Value.AccumInterestShortfall,
                    InterestShortfallPayback = cf.Value.InterestShortfallPayback,
                    ExcessInterest = cf.Value.ExcessInterest,
                    IndexValue = cf.Value.IndexValue,
                    FloaterMargin = cf.Value.FloaterMargin,
                    AccrualDays = cf.Value.AccrualDays,
                    IsLockedOut = cf.Value.IsLockedOut
                });
            }

            response.TrancheCashflows[trancheName] = cashflowList;

            // Calculate summary
            var lastCf = cashflowList.LastOrDefault();
            var origBal = cashflowList.FirstOrDefault()?.BeginBalance ?? 0;
            var totalWritedown = cashflowList.Sum(c => c.Writedown);
            var (wal, balanceWal) = TrancheWal.Compute(
                cashflowList, settleDate,
                trancheCf.Key.CashflowTypeEnum == CashflowType.InterestOnly);
            response.Summary.TranchesSummary[trancheName] = new TrancheSummaryDto
            {
                Wal = wal,
                BalanceWal = balanceWal,
                NetReductionWal = TrancheWal.NetReduction(cashflowList, settleDate),
                TotalPrincipal = cashflowList.Sum(c => c.ScheduledPrincipal + c.UnscheduledPrincipal),
                TotalInterest = cashflowList.Sum(c => c.Interest),
                TotalExpense = cashflowList.Sum(c => c.Expense),
                TotalWritedown = totalWritedown,
                WritedownPct = origBal > 0 ? totalWritedown / origBal : 0,
                FinalBalance = lastCf?.Balance ?? 0,
                FinalFactor = lastCf?.Factor ?? 0
            };
        }

        response.Summary.TotalPeriods = response.TrancheCashflows.Values.FirstOrDefault()?.Count ?? 0;

        // Convert class cashflows for tranches that don't have DynamicTranches (expenses, certificates, reserves)
        foreach (var classCf in dealCashflows.ClassCashflows)
        {
            // Process expense, certificate, and reserve tranches (they only have DynamicClasses, not DynamicTranches)
            if (classCf.Key.CashflowTypeEnum != CashflowType.Expense &&
                classCf.Key.CashflowTypeEnum != CashflowType.Reserve &&
                classCf.Key.TrancheTypeEnum != TrancheTypeEnum.Certificate &&
                classCf.Key.TrancheTypeEnum != TrancheTypeEnum.CapFundsReserve)
                continue;

            var trancheName = classCf.Key.TrancheName;
            if (response.TrancheCashflows.ContainsKey(trancheName))
                continue; // Skip if already added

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
                    Coupon = cf.Value.Coupon,
                    EffectiveCoupon = cf.Value.EffectiveCoupon,
                    Expense = cf.Value.Expense,
                    ExpenseShortfall = cf.Value.ExpenseShortfall,
                    Writedown = cf.Value.Writedown,
                    CumWritedown = cf.Value.CumWritedown,
                    ModificationLoss = cf.Value.ModificationLoss,
                    ModificationWritedown = cf.Value.ModificationWritedown,
                    CapitalizedInterest = cf.Value.CapitalizedInterest,
                    RedemptionInterest = cf.Value.RedemptionInterest,
                    PrepaymentPenalty = cf.Value.PrepaymentPenalty,
                    Factor = cf.Value.Factor,
                    CreditSupport = cf.Value.CreditSupport,
                    BeginCreditSupport = cf.Value.BeginCreditSupport,
                    InterestShortfall = cf.Value.InterestShortfall,
                    AccumInterestShortfall = cf.Value.AccumInterestShortfall,
                    InterestShortfallPayback = cf.Value.InterestShortfallPayback,
                    ExcessInterest = cf.Value.ExcessInterest,
                    IndexValue = cf.Value.IndexValue,
                    FloaterMargin = cf.Value.FloaterMargin,
                    AccrualDays = cf.Value.AccrualDays,
                    IsLockedOut = cf.Value.IsLockedOut
                });
            }

            // For Certificate tranches, always include even if no cashflows (to show balance tracking)
            // For Expense tranches, only include if they have cashflows
            if (cashflowList.Any() || classCf.Key.TrancheTypeEnum == TrancheTypeEnum.Certificate)
            {
                response.TrancheCashflows[trancheName] = cashflowList;

                // Calculate summary
                var lastCf = cashflowList.LastOrDefault();
                var origBal = cashflowList.FirstOrDefault()?.BeginBalance ?? 0;
                var totalWritedown = cashflowList.Sum(c => c.Writedown);
                var (wal, balanceWal) = TrancheWal.Compute(
                    cashflowList, settleDate,
                    classCf.Key.CashflowTypeEnum == CashflowType.InterestOnly);
                response.Summary.TranchesSummary[trancheName] = new TrancheSummaryDto
                {
                    Wal = wal,
                    BalanceWal = balanceWal,
                    NetReductionWal = TrancheWal.NetReduction(cashflowList, settleDate),
                    TotalPrincipal = cashflowList.Sum(c => c.ScheduledPrincipal + c.UnscheduledPrincipal),
                    TotalInterest = cashflowList.Sum(c => c.Interest),
                    TotalExpense = cashflowList.Sum(c => c.Expense),
                    TotalWritedown = totalWritedown,
                    WritedownPct = origBal > 0 ? totalWritedown / origBal : 0,
                    FinalBalance = lastCf?.Balance ?? 0,
                    FinalFactor = lastCf?.Factor ?? 0
                };
            }
        }

        // Convert trigger results — see TriggerResultDtoConverter for
        // the period-by-date derivation and date normalization. Period
        // is a 1-based index over the distinct cashflow dates that
        // appear in TriggerResults; triggers tested on the same date
        // share a period number.
        if (dealCashflows.TriggerResults != null)
        {
            var periodByDate = TriggerResultDtoConverter.BuildPeriodByDateIndex(
                dealCashflows.TriggerResults.Select(tr => tr.CashflowDate));
            foreach (var tr in dealCashflows.TriggerResults)
            {
                response.TriggerResults.Add(TriggerResultDtoConverter.ToDto(tr, periodByDate));
            }
        }

        // Get earliest termination date
        if (dealCashflows.EarliestTerminationDates.Any())
            response.TerminationDate = dealCashflows.EarliestTerminationDates.Values.Min();

        return response;
    }
}