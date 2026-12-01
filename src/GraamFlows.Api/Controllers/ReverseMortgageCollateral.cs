using GraamFlows.Api.Models;
using GraamFlows.Api.Validation;
using GraamFlows.AssetCashflowEngine;
using GraamFlows.Objects.DataObjects;
using GraamFlows.Objects.TypeEnum;

namespace GraamFlows.Api.Controllers;

/// <summary>
///     <c>calc-collateral</c> for reverse mortgage participations (<see cref="ReverseMortgageProjection" />,
///     graam-flows E-H1): the request's lines read and checked, projected per group, and returned as
///     cashflow rows. A row's <see cref="PeriodCashflowDto.UnscheduledPrincipal" /> is the cash the
///     participations paid, principal and accrued interest as one amount, its
///     <see cref="PeriodCashflowDto.AccruedInterest" /> the interest added to their balance.
/// </summary>
internal static class ReverseMortgageCollateral
{
    /// <summary>The <see cref="AssetDto.AssetType" /> of a reverse mortgage participation.</summary>
    public const string AssetType = "ReverseMortgageParticipation";

    /// <summary>Whether the request holds any reverse mortgage participation.</summary>
    public static bool Holds(CalcCollateralRequest request) =>
        request.Assets.Any(IsParticipation);

    private static bool IsParticipation(AssetDto a) =>
        string.Equals(a.AssetType, AssetType, StringComparison.OrdinalIgnoreCase);

    /// <summary>The response, or why the request is refused.</summary>
    public static (CalcCollateralResponse? Response, string? Error) Calculate(
        CalcCollateralRequest request, MarketRateResolution marketRates, IRateProvider rateProvider)
    {
        var forward = request.Assets.Where(a => !IsParticipation(a)).Select(Name).ToList();
        if (forward.Count > 0)
            return (null,
                "A request holding reverse mortgage participations holds only them; "
                + $"{string.Join(", ", forward.Take(5))} {(forward.Count == 1 ? "is a forward loan" : "are forward loans")}");

        var (assumptions, assumptionsError) = ReadAssumptions(request.ReverseMortgageAssumptions);
        if (assumptionsError != null)
            return (null, assumptionsError);

        var lines = new List<ReverseMortgageLine>();
        foreach (var asset in request.Assets)
        {
            var (line, error) = ReadLine(asset, request.ProjectionDate, rateProvider);
            if (error != null)
                return (null, error);
            lines.Add(line!);
        }

        var rows = new List<PeriodCashflowDto>();
        foreach (var group in lines.GroupBy(l => l.Group).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            foreach (var p in ReverseMortgageProjection.Project(group.ToList(), assumptions!))
                rows.Add(ToRow(p, group.Key, request.ProjectionDate));
        }

        rows = rows.OrderBy(r => r.CashflowDate).ThenBy(r => r.GroupNum, StringComparer.Ordinal).ToList();
        var first = rows.Where(r => r.Period == 1).ToList();
        var original = first.Sum(r => r.BeginBalance);
        var response = new CalcCollateralResponse
        {
            Cashflows = rows,
            Summary = new CollateralSummaryDto
            {
                TotalPeriods = rows.Count == 0 ? 0 : rows.Max(r => r.Period),
                OriginalBalance = original,
                Wac = original > 0 ? first.Sum(r => r.Wac * r.BeginBalance) / original : 0,
                TotalUnscheduledPrincipal = rows.Sum(r => r.UnscheduledPrincipal),
                TotalInterest = 0,
            },
            MarketRateResolution = marketRates.Describe(),
        };
        return (response, null);
    }

    private static string Name(AssetDto a) => a.AssetId ?? a.AssetName;

    private static (ReverseMortgageAssumptions?, string?) ReadAssumptions(ReverseMortgageAssumptionsDto? dto)
    {
        const string where = "reverseMortgageAssumptions";
        if (dto == null)
            return (null, $"A request holding reverse mortgage participations states {where}; it states none");
        var missing = new List<string>();
        if (dto.TerminationCprByAge is not { Length: > 0 }) missing.Add("terminationCprByAge");
        if (dto.DrawRateByAge is not { Length: > 0 }) missing.Add("drawRateByAge");
        if (dto.BuyoutThresholdPct is not > 0) missing.Add("buyoutThresholdPct");
        if (dto.MaximumTermMonths is not > 0) missing.Add("maximumTermMonths");
        if (missing.Count > 0)
            return (null, $"{where} states no {string.Join(", ", missing)}: each is the offering document's, never defaulted");
        var bad = dto.TerminationCprByAge!.Concat(dto.DrawRateByAge!).Any(v => !double.IsFinite(v) || v < 0 || v >= 100)
                  || !double.IsFinite(dto.TerminationSpeedPct) || dto.TerminationSpeedPct < 0;
        if (bad)
            return (null, $"{where}: each rate by age must be at least 0% and under 100%, and the speed at least 0%");
        if (dto.TerminationCprByAge!.Any(v => dto.TerminationSpeedPct / 100.0 * v >= 100))
            return (null, $"{where}: a speed of {dto.TerminationSpeedPct}% takes a termination rate to 100% or more");
        return (new ReverseMortgageAssumptions
        {
            TerminationCprByAge = dto.TerminationCprByAge!,
            TerminationSpeedPct = dto.TerminationSpeedPct,
            DrawRateByAge = dto.DrawRateByAge!,
            BuyoutThresholdPct = dto.BuyoutThresholdPct!.Value,
            MaximumTermMonths = dto.MaximumTermMonths!.Value,
        }, null);
    }

    private static (ReverseMortgageLine?, string?) ReadLine(
        AssetDto asset, DateTime projectionDate, IRateProvider rateProvider)
    {
        var id = Name(asset);
        var rm = asset.ReverseMortgage;
        if (rm == null)
            return (null, $"Reverse mortgage participation {id} states no reverseMortgage terms");

        var amounts = new[]
        {
            rm.ParticipationBalance, rm.LoanBalance, rm.GrossRate, rm.MipRate, rm.ServicingFeeMargin,
            rm.MonthlyServicingFee, rm.InitialScheduledDraw, rm.SubsequentScheduledDraw,
            rm.AvailableLineOfCredit, rm.MaximumClaimAmount, rm.InitialAvailableLineOfCredit ?? 0,
        };
        if (amounts.Any(v => !double.IsFinite(v) || v < 0) || rm.Age < 0 || rm.RemainingDrawTerm is < 0)
            return (null, $"Reverse mortgage participation {id}: every amount, rate, age and term must be at least 0");
        if (rm.ShareInTrust is <= 0 or > 1 || !double.IsFinite(rm.ShareInTrust))
            return (null, $"Reverse mortgage participation {id}: shareInTrust must be over 0 and at most 1, not {rm.ShareInTrust}");
        if (rm.MaximumClaimAmount <= 0)
            return (null, $"Reverse mortgage participation {id} states no maximum claim amount, which decides its buyout");

        var rateType = rm.RateType?.Trim().ToUpperInvariant() switch
        {
            "FIXED" => ReverseMortgageRateType.Fixed,
            "ADJUSTABLE" => (ReverseMortgageRateType?)ReverseMortgageRateType.Adjustable,
            _ => null,
        };
        if (rateType == null)
            return (null, $"Reverse mortgage participation {id}: rateType is FIXED or ADJUSTABLE, not '{rm.RateType}'");

        var line = new ReverseMortgageLine
        {
            Id = id,
            Group = asset.GroupNum ?? "0",
            ParticipationBalance = rm.ParticipationBalance,
            LoanBalance = rm.LoanBalance,
            ShareInTrust = rm.ShareInTrust,
            Age = rm.Age,
            RateType = rateType.Value,
            GrossRate = rm.GrossRate,
            MipRate = rm.MipRate,
            ServicingFeeMargin = rm.ServicingFeeMargin,
            MonthlyServicingFee = rm.MonthlyServicingFee,
            InitialScheduledDraw = rm.InitialScheduledDraw,
            SubsequentScheduledDraw = rm.SubsequentScheduledDraw,
            RemainingDrawTerm = rm.RemainingDrawTerm,
            InitialAvailableLineOfCredit = rm.InitialAvailableLineOfCredit,
            AvailableLineOfCredit = rm.AvailableLineOfCredit,
            MaximumClaimAmount = rm.MaximumClaimAmount,
        };
        if (rateType == ReverseMortgageRateType.Fixed)
            return (line, null);

        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(rm.Index)) missing.Add("index");
        if (rm.GrossMargin == null) missing.Add("grossMargin");
        if (rm.LifetimeFloor == null) missing.Add("lifetimeFloor");
        if (rm.LifetimeCap == null) missing.Add("lifetimeCap");
        if (rm.ResetFrequency == null) missing.Add("resetFrequency");
        if (rm.MonthsToNextReset == null) missing.Add("monthsToNextReset");
        if (missing.Count > 0)
            return (null, $"Adjustable reverse mortgage participation {id} states no {string.Join(", ", missing)}");
        if (!MarketRateResolver.TryParseIndex(rm.Index, out var index))
            return (null, $"Adjustable reverse mortgage participation {id}: '{rm.Index}' is no engine index");
        var frequency = rm.ResetFrequency!.Trim().ToUpperInvariant() switch
        {
            "MONTHLY" => ReverseMortgageResetFrequency.Monthly,
            "ANNUAL" => (ReverseMortgageResetFrequency?)ReverseMortgageResetFrequency.Annual,
            _ => null,
        };
        if (frequency == null)
            return (null, $"Adjustable reverse mortgage participation {id}: resetFrequency is MONTHLY or ANNUAL, not '{rm.ResetFrequency}'");
        if (frequency == ReverseMortgageResetFrequency.Monthly && rm.AnnualAdjustmentCap != null)
            return (null, $"Adjustable reverse mortgage participation {id} resets monthly and states an annual adjustment cap, which applies only at an annual reset");
        if (rm.MonthsToNextReset < 0)
            return (null, $"Adjustable reverse mortgage participation {id}: monthsToNextReset is 0 or more");
        if (rm.LifetimeFloor > rm.LifetimeCap || rm.AnnualAdjustmentCap is < 0)
            return (null, $"Adjustable reverse mortgage participation {id}: its lifetime floor is above its cap, or its annual cap is negative");

        return (line with
        {
            GrossMargin = rm.GrossMargin!.Value,
            LifetimeFloor = rm.LifetimeFloor!.Value,
            LifetimeCap = rm.LifetimeCap!.Value,
            ResetFrequency = frequency.Value,
            // The document counts months after the cut-off month; the reset applies the month after.
            NextResetMonth = rm.MonthsToNextReset!.Value + 1,
            AnnualAdjustmentCap = rm.AnnualAdjustmentCap,
            IndexForMonth = m => rateProvider.GetRate(index, projectionDate.AddMonths(m - 1)),
        }, null);
    }

    private static PeriodCashflowDto ToRow(ReverseMortgagePeriod p, string group, DateTime projectionDate)
    {
        // Terminations and buyouts are paid on the last day of the month.
        var month = projectionDate.AddMonths(p.Month - 1);
        var date = new DateTime(month.Year, month.Month, DateTime.DaysInMonth(month.Year, month.Month));
        return new PeriodCashflowDto
        {
            Period = p.Month,
            CashflowDate = date,
            GroupNum = group,
            BeginBalance = p.BeginBalance,
            Balance = p.Balance,
            UnscheduledPrincipal = p.Cash,
            AccruedInterest = p.InterestAccrued,
            Wac = p.BeginBalance > 0 ? p.RateWeighted / p.BeginBalance : 0,
            NetWac = p.BeginBalance > 0 ? p.InterestAccrued * 1200 / p.BeginBalance : 0,
            ReverseMortgage = new ReverseMortgagePeriodDto
            {
                LoanBalance = p.LoanBalance,
                UnscheduledDraws = p.UnscheduledDraws,
                ScheduledDraws = p.ScheduledDraws,
                ServicingFeeDraws = p.ServicingFeeDraws,
                MortgageInsurancePremium = p.MortgageInsurancePremium,
                BuyoutCash = p.BuyoutCash,
                LinesBoughtOut = p.LinesBoughtOut,
            },
        };
    }
}
