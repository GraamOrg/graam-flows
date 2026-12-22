using System.Diagnostics;
using GraamFlows.Api.Models;
using GraamFlows.Objects.DataObjects;
using GraamFlows.Objects.TypeEnum;
using GraamFlows.Util.Calender;
using GraamFlows.Util.Calender.DayCounters;
using GraamFlows.Util.TermStructure;
using Microsoft.AspNetCore.Mvc;
using CashflowCalculator = GraamFlows.Util.Finance.Cashflow;

namespace GraamFlows.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class PricingController : ControllerBase
{
    private readonly ILogger<PricingController> _logger;

    public PricingController(ILogger<PricingController> logger)
    {
        _logger = logger;
    }

    [HttpPost]
    public ActionResult<PricingResponse> Stats([FromBody] PricingRequest request)
    {
        var stopwatch = Stopwatch.StartNew();
        _logger.LogInformation("pricing | {InputType} {InputValue} | {Cashflows:N0} cashflows",
            request.Params.InputType, request.Params.InputValue, request.Cashflows.Count);

        // An unknown day count or compounding is refused, naming the accepted values, before anything
        // is priced on a convention the request did not ask for.
        try
        {
            GetDayCounter(request.Params.DayCount);
            GetCompounding(request.Params.Compounding);
            GetFrequency(request.Params.Compounding);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }

        try
        {
            var result = Compute(request);
            stopwatch.Stop();
            _logger.LogInformation("pricing done in {ElapsedMs:N0} ms, price {Price:F4} yield {Yield:F4} WAL {Wal:F2}",
                stopwatch.ElapsedMilliseconds, result.Price, result.Yield, result.Wal);
            return Ok(result);
        }
        catch (PricingInputException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            _logger.LogError(ex, "pricing failed after {ElapsedMs:N0} ms", stopwatch.ElapsedMilliseconds);
            return BadRequest(new { error = ex.Message, stackTrace = ex.StackTrace });
        }
    }

    /// <summary>
    ///     A price, yield and their companions for one cashflow stream: the whole of what this endpoint
    ///     answers, and what <c>/api/Waterfall</c>'s <c>pricing</c> answers for a class off its own run, so
    ///     the two are one calculation. A request the inputs make unanswerable throws
    ///     <see cref="PricingInputException" />; a stream the solver cannot price throws as it always did.
    /// </summary>
    /// <summary>
    ///     The accrued interest <see cref="Compute" /> reports for <paramref name="request" />'s stream, per 100,
    ///     without pricing it: it depends on the stream and its settlement, never on the price.
    /// </summary>
    internal static double Accrued(PricingRequest request) =>
        new CashflowCalculator(BuildCashflowStream(request.Cashflows, request.Params), new MarketRates())
            .AccruedAmount();

    internal static PricingResponse Compute(PricingRequest request)
    {
        // 1. Build cashflow stream from DTOs
        var cashflowStream = BuildCashflowStream(request.Cashflows, request.Params);

        // 2. Build term structure if rates provided
        ITermStructure? curve = null;
        IMarketRates marketRates;

        if (request.Rates != null && request.Rates.Count > 0)
        {
            curve = BuildTermStructure(request.Rates, cashflowStream.SettleDate, cashflowStream.DayCounter,
                cashflowStream.Compounding, cashflowStream.Frequency);
            marketRates = new MarketRates
            {
                ParCurve = curve,
                ImpliedSpotCurve = curve
            };
        }
        else
        {
            // Create empty market rates - only yield calculations will work
            marketRates = new MarketRates();
        }

        // 3. Create Cashflow calculator
        var cf = new CashflowCalculator(cashflowStream, marketRates);

        // 4. Calculate based on input type
        double price;
        double? yield = null;
        double? spread = null;
        double? dm = null;
        double? duration = null;

        var inputType = request.Params.InputType.ToLower();

        switch (inputType)
        {
            case "price":
                price = request.Params.InputValue;
                yield = cf.YieldFromPrice(price);
                if (curve != null)
                {
                    spread = cf.SpreadFromPrice(CurveType.InterpolatedYieldCurve, price);
                    dm = CalculateDm(cf, cashflowStream, price);
                    duration = cf.ModifiedDuration(CurveType.InterpolatedYieldCurve, price, spread.Value, 1.0);
                }
                break;

            case "yield":
                yield = request.Params.InputValue;
                price = cf.PriceFromYield(yield.Value);
                if (curve != null)
                {
                    spread = cf.SpreadFromPrice(CurveType.InterpolatedYieldCurve, price);
                    dm = CalculateDm(cf, cashflowStream, price);
                    duration = cf.ModifiedDuration(CurveType.InterpolatedYieldCurve, price, spread.Value, 1.0);
                }
                break;

            case "spread":
                if (curve == null)
                    throw new PricingInputException("Rates must be provided when input_type is 'spread'");

                spread = request.Params.InputValue;
                price = cf.PriceFromSpread(CurveType.InterpolatedYieldCurve, spread.Value);
                yield = cf.YieldFromPrice(price);
                dm = CalculateDm(cf, cashflowStream, price);
                duration = cf.ModifiedDuration(CurveType.InterpolatedYieldCurve, price, spread.Value, 1.0);
                break;

            default:
                throw new PricingInputException(
                    $"Unknown input_type: {inputType}. Must be 'price', 'yield', or 'spread'");
        }

        // 5. Always calculate these
        var wal = cf.WeightedAverageLife();
        var accrued = cf.AccruedAmount();
        var dirtyPrice = price + accrued;

        return new PricingResponse
        {
            Price = price,
            Yield = yield,
            Spread = spread,
            Dm = dm,
            ModifiedDuration = duration,
            Wal = wal,
            AccruedInterest = accrued,
            DirtyPrice = dirtyPrice
        };
    }

    private static double? CalculateDm(CashflowCalculator cf, ICashflowStream cashflowStream, double price)
    {
        // DM requires index values on cashflows
        if (!cashflowStream.Cashflows.Any(c => c.IndexValue > 0))
            return null;

        return cf.SpreadFromPrice(CurveType.DiscountMargin, price);
    }

    private static ICashflowStream BuildCashflowStream(List<CashflowEntryDto> cashflows, PricingParamsDto parms)
    {
        var dayCounter = GetDayCounter(parms.DayCount);
        var compounding = GetCompounding(parms.Compounding);
        var frequency = GetFrequency(parms.Compounding);

        var cfList = new List<ICashflow>();
        double prevBalance = parms.Balance;

        foreach (var dto in cashflows.OrderBy(c => c.Date))
        {
            cfList.Add(new CashflowImpl
            {
                CashflowDate = dto.Date,
                Interest = dto.Interest,
                Principal = dto.Principal,
                Balance = dto.Balance,
                PrevBalance = prevBalance,
                Cashflow = dto.Interest + dto.Principal,
                IndexValue = dto.IndexValue ?? 0,
                PrepaymentPenalty = dto.PrepaymentPenalty
            });
            prevBalance = dto.Balance;
        }

        return new CashflowStreamImpl
        {
            Cashflows = cfList,
            SettleDate = parms.SettleDate,
            Balance = parms.Balance,
            DayCounter = dayCounter,
            Compounding = compounding,
            Frequency = frequency,
            StartAccrualPeriod = parms.StartAccrualPeriod ?? DateTime.MinValue,
            PayDelay = parms.PayDelay,
            IsIo = parms.IsIo
        };
    }

    private static ITermStructure BuildTermStructure(List<double[]> rates, DateTime settleDate,
        IDayCounter dayCounter, CompoundingTypeEnum compounding, FrequencyTypeEnum frequency)
    {
        var interestRates = rates
            .OrderBy(r => r[0])
            .Select(r => new InterestRate(r[0], r[1] / 100.0, dayCounter, compounding, frequency))
            .Cast<IInterestRate>()
            .ToList();

        return new TermStructure(settleDate, interestRates);
    }

    /// <summary>
    ///     A price's day count, read as the waterfall reads a class's: by <see cref="CalendarFactory" />
    ///     first, so every name the waterfall knows prices on the same counter. "30/360 SIA" was missing
    ///     from the switch below and fell to its Actual360 default, so a class accruing 30/360 SIA was
    ///     discounted Actual/360 and its yield came out about 365/360 off. The switch now reads only
    ///     the spellings the factory does not (spaces, "30360"); a name neither reads is refused with 400.
    /// </summary>
    internal static IDayCounter GetDayCounter(string dayCount)
    {
        if (string.IsNullOrWhiteSpace(dayCount))
            throw new ArgumentException($"day_count is required. {AcceptedDayCounts}");

        if (CalendarFactory.TryGetDayCounter(dayCount) is { } named)
            return named;

        // A name neither reads is refused, not priced on Actual/360: a typo would otherwise come back
        // 200 on a convention nobody asked for.
        return dayCount.ToLower().Replace("/", "").Replace(" ", "") switch
        {
            "actual360" or "act360" => new Actual360(),
            "actual365" or "act365" => new Actual365(),
            "30360" or "thirty360" => new Thirty360Us(),
            "30360us" => new Thirty360Us(),
            "30360sia" or "thirty360sia" => new Thirty360Sia(),
            "30360e" or "30e360" => new Thirty360E(),
            "actualactual" or "actact" or "actualactualisda" => new ActualActualISDA(),
            _ => throw new ArgumentException($"Unknown day_count '{dayCount}'. {AcceptedDayCounts}")
        };
    }

    private const string AcceptedDayCounts =
        "Accepted (case-insensitive): Actual/360 (ACT/360), Actual/365 (ACT/365), 30/360 (30/360 US), " +
        "30/360 SIA, 30E/360, Actual/Actual ISDA (ACT/ACT), Actual/Actual ISMA, or any other name the " +
        "waterfall's day counts accept.";

    private const string AcceptedCompoundings =
        "Accepted (case-insensitive): Simple, Continuous, Compounded (semiannual), Annual, SemiAnnual, " +
        "Quarterly, Monthly.";

    internal static CompoundingTypeEnum GetCompounding(string compounding)
    {
        return compounding?.ToLower() switch
        {
            "simple" => CompoundingTypeEnum.Simple,
            "continuous" => CompoundingTypeEnum.Continuous,
            "compounded" or "annual" or "annually" or "semiannual" or "semiannually" or "quarterly" or "monthly"
                => CompoundingTypeEnum.Compounded,
            _ => throw new ArgumentException($"Unknown compounding '{compounding}'. {AcceptedCompoundings}")
        };
    }

    internal static FrequencyTypeEnum GetFrequency(string compounding)
    {
        return compounding?.ToLower() switch
        {
            "annual" or "annually" => FrequencyTypeEnum.Annual,
            "semiannual" or "semiannually" => FrequencyTypeEnum.Semiannual,
            "quarterly" => FrequencyTypeEnum.Quarterly,
            "monthly" => FrequencyTypeEnum.Monthly,
            // "Compounded" means semiannual; Simple and Continuous do not read a frequency.
            "compounded" or "simple" or "continuous" => FrequencyTypeEnum.Semiannual,
            _ => throw new ArgumentException($"Unknown compounding '{compounding}'. {AcceptedCompoundings}")
        };
    }
}

/// <summary>A pricing request its own inputs make unanswerable (400, as the endpoint always answered it).</summary>
public sealed class PricingInputException : ArgumentException
{
    public PricingInputException(string message) : base(message) { }
}
