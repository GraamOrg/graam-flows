namespace GraamFlows.AssetCashflowEngine;

/// <summary>How a reverse mortgage's note rate is set.</summary>
public enum ReverseMortgageRateType
{
    Fixed,
    Adjustable
}

/// <summary>How often an adjustable reverse mortgage's rate resets once it starts resetting.</summary>
public enum ReverseMortgageResetFrequency
{
    Monthly,
    Annual
}

/// <summary>
///     One representative line of reverse mortgages (an FHA Home Equity Conversion Mortgage, 24 CFR
///     part 206) and the participation in it that a pool holds. Every amount is in dollars and every
///     rate in percent per annum, as an offering document states them for the line.
/// </summary>
public sealed record ReverseMortgageLine
{
    public string Id { get; init; } = "";
    public string Group { get; init; } = "0";

    /// <summary>The pool's participation in the line at the cut-off: what accretes and is paid.</summary>
    public double ParticipationBalance { get; init; }

    /// <summary>The line's whole loan balance, at least the participation: it drives the buyout.</summary>
    public double LoanBalance { get; init; }

    /// <summary>The fraction of the pool the trust owns (0 to 1); scales every amount reported.</summary>
    public double ShareInTrust { get; init; } = 1.0;

    /// <summary>The loans' age in months at the cut-off.</summary>
    public int Age { get; init; }

    public ReverseMortgageRateType RateType { get; init; }

    /// <summary>The note rate now; an adjustable line's until its first reset.</summary>
    public double GrossRate { get; init; }

    /// <summary>An adjustable line's index, read from the run's rate provider in percent.</summary>
    public Func<int, double>? IndexForMonth { get; init; }

    public double GrossMargin { get; init; }
    public double LifetimeFloor { get; init; }
    public double LifetimeCap { get; init; } = double.PositiveInfinity;
    public ReverseMortgageResetFrequency ResetFrequency { get; init; } = ReverseMortgageResetFrequency.Monthly;

    /// <summary>The first projection month (1 is the cut-off month) the reset rate applies.</summary>
    public int NextResetMonth { get; init; } = 1;

    /// <summary>The most an annual reset may move the rate, in percent; null when none is stated.</summary>
    public double? AnnualAdjustmentCap { get; init; }

    /// <summary>The annual mortgage insurance premium, accruing to the loan.</summary>
    public double MipRate { get; init; }

    /// <summary>The participation accrues at the note rate less this margin.</summary>
    public double ServicingFeeMargin { get; init; }

    /// <summary>The monthly servicing fee added to the loan; 0 when none.</summary>
    public double MonthlyServicingFee { get; init; }

    /// <summary>The scheduled draw while the loans are 12 months old or younger.</summary>
    public double InitialScheduledDraw { get; init; }

    /// <summary>The scheduled draw after the loans' first 12 months.</summary>
    public double SubsequentScheduledDraw { get; init; }

    /// <summary>Months of scheduled draws left for a term plan; null for tenure (no end); 0 for none.</summary>
    public int? RemainingDrawTerm { get; init; }

    /// <summary>
    ///     What remains of the first 12 months' cap on unscheduled draws; null when the line has no
    ///     first-year restriction.
    /// </summary>
    public double? InitialAvailableLineOfCredit { get; init; }

    /// <summary>The unused line of credit at the cut-off.</summary>
    public double AvailableLineOfCredit { get; init; }

    public double MaximumClaimAmount { get; init; }
}

/// <summary>The run's assumptions for every reverse mortgage line, as the offering document states them.</summary>
public sealed record ReverseMortgageAssumptions
{
    /// <summary>The annual termination rate (CPR %) by loan age, index 0 for age 1; the last value holds.</summary>
    public IReadOnlyList<double> TerminationCprByAge { get; init; } = Array.Empty<double>();

    /// <summary>The run's speed, in percent of <see cref="TerminationCprByAge" />.</summary>
    public double TerminationSpeedPct { get; init; } = 100.0;

    /// <summary>The annual draw rate (%) by loan age, index 0 for age 1; the last value holds.</summary>
    public IReadOnlyList<double> DrawRateByAge { get; init; } = Array.Empty<double>();

    /// <summary>The loan balance, in percent of the maximum claim amount, at which the line is bought out.</summary>
    public double BuyoutThresholdPct { get; init; }

    /// <summary>The loan age in months at which a line still outstanding is bought out.</summary>
    public int MaximumTermMonths { get; init; }
}

/// <summary>One projection month of a set of lines, each amount scaled by its line's share in the trust.</summary>
public sealed class ReverseMortgagePeriod
{
    /// <summary>1 is the cut-off month.</summary>
    public int Month { get; init; }

    public double BeginBalance { get; set; }

    /// <summary>The participation's interest for the month, added to its balance.</summary>
    public double InterestAccrued { get; set; }

    /// <summary>What the participation paid at month end: principal and accrued interest as one amount.</summary>
    public double Cash { get; set; }

    /// <summary>The part of <see cref="Cash" /> paid by a buyout.</summary>
    public double BuyoutCash { get; set; }

    public double Balance { get; set; }

    /// <summary>Σ participation × note rate, for the period's weighted average note rate.</summary>
    public double RateWeighted { get; set; }

    public double LoanBalance { get; set; }
    public double UnscheduledDraws { get; set; }
    public double ScheduledDraws { get; set; }
    public double ServicingFeeDraws { get; set; }
    public double MortgageInsurancePremium { get; set; }
    public int LinesBoughtOut { get; set; }
}

/// <summary>
///     The monthly projection of reverse mortgage participations (graam-flows E-H1).
///     <para>
///         A participation has no scheduled payment. It accretes interest at the note rate less the
///         servicing fee margin, and pays only when its loan is repaid or bought out. The loan is larger:
///         draws, the mortgage insurance premium and the servicing fee add to it through other
///         participations, and it is the loan, against the maximum claim amount, that decides the buyout.
///     </para>
///     <para>
///         Month m (1 is the cut-off month), loan age a = cut-off age + m:
///         <list type="number">
///             <item>The rate: fixed, or an adjustable line's index + margin within its lifetime floor and cap
///                 (and its annual cap at an annual reset) from its first reset month.</item>
///             <item>Draws on the 1st: unscheduled, the maximum claim amount × the monthly equivalent of the age's
///                 annual draw rate, within the available line (and in the first 12 months what remains of the
///                 initial line); the scheduled draw for a term or tenure plan; the servicing fee. All add to the
///                 loan; the unscheduled draw uses the line.</item>
///             <item>Accrual: the loan at (rate + MIP)/12 on its balance after the draws; the participation at
///                 (rate − servicing fee margin)/12, the month's interest accrued. The available line and what
///                 remains of the initial line grow at (rate + MIP)/12: the principal limit grows by the note
///                 rate plus the MIP rate each month (24 CFR 206.3), and the line is the limit less the balance.</item>
///             <item>Terminations at month end: SMM = 1 − (1 − speed × CPR[a])^(1/12) of the participation is paid,
///                 and every balance and draw of the line scales by (1 − SMM), a representative line.</item>
///             <item>The buyout at month end: a line whose loan reaches the threshold share of its maximum claim
///                 amount, or whose age reaches the maximum term, is paid its whole participation and closes.</item>
///         </list>
///     </para>
/// </summary>
public static class ReverseMortgageProjection
{
    /// <summary>
    ///     The months of <paramref name="lines" />, summed, from the cut-off month until every line is closed
    ///     (at most the maximum term). Pure: the lines are not changed.
    /// </summary>
    public static List<ReverseMortgagePeriod> Project(
        IReadOnlyList<ReverseMortgageLine> lines, ReverseMortgageAssumptions assumptions)
    {
        if (assumptions.TerminationCprByAge.Count == 0)
            throw new ArgumentException("reverse mortgage assumptions state no termination rate by age");
        if (assumptions.DrawRateByAge.Count == 0)
            throw new ArgumentException("reverse mortgage assumptions state no draw rate by age");
        if (assumptions.BuyoutThresholdPct <= 0)
            throw new ArgumentException("reverse mortgage assumptions state no buyout threshold");
        if (assumptions.MaximumTermMonths <= 0)
            throw new ArgumentException("reverse mortgage assumptions state no maximum term");

        var states = lines.Select(l => new LineState(l)).ToList();
        var maxMonths = lines.Count == 0
            ? 0
            : Math.Max(1, assumptions.MaximumTermMonths - lines.Min(l => l.Age));
        var periods = new List<ReverseMortgagePeriod>();
        for (var m = 1; m <= maxMonths && states.Any(s => s.Open); m++)
        {
            var period = new ReverseMortgagePeriod { Month = m };
            foreach (var s in states.Where(s => s.Open))
                s.Step(m, assumptions, period);
            periods.Add(period);
        }

        return periods;
    }

    /// <summary>A vector by loan age: index 0 is age 1, an age past the end takes the last value.</summary>
    internal static double ByAge(IReadOnlyList<double> vector, int age)
    {
        var i = Math.Clamp(age, 1, vector.Count) - 1;
        return vector[i];
    }

    private sealed class LineState
    {
        private readonly ReverseMortgageLine _line;
        private double _participation;
        private double _loan;
        private double _mca;
        private double _lineOfCredit;
        private double? _initialLine;
        private double _initialDraw;
        private double _subsequentDraw;
        private double _fee;
        private int? _drawTerm;
        private double _rate;

        public LineState(ReverseMortgageLine line)
        {
            _line = line;
            _participation = line.ParticipationBalance;
            _loan = line.LoanBalance;
            _mca = line.MaximumClaimAmount;
            _lineOfCredit = line.AvailableLineOfCredit;
            _initialLine = line.InitialAvailableLineOfCredit;
            _initialDraw = line.InitialScheduledDraw;
            _subsequentDraw = line.SubsequentScheduledDraw;
            _fee = line.MonthlyServicingFee;
            _drawTerm = line.RemainingDrawTerm;
            _rate = line.GrossRate;
        }

        public bool Open { get; private set; } = true;

        public void Step(int m, ReverseMortgageAssumptions a, ReverseMortgagePeriod p)
        {
            var share = _line.ShareInTrust;
            var age = _line.Age + m;
            var rate = RateFor(m) / 100.0;
            p.BeginBalance += share * _participation;
            p.RateWeighted += share * _participation * rate * 100.0;

            // Draws on the 1st.
            var unscheduled = 0.0;
            if (_lineOfCredit > 0)
            {
                var annual = ByAge(a.DrawRateByAge, age) / 100.0;
                unscheduled = Math.Min(_mca * (1 - Math.Pow(1 - annual, 1.0 / 12)), _lineOfCredit);
                if (age <= 12 && _initialLine is { } remaining)
                {
                    unscheduled = Math.Min(unscheduled, remaining);
                    _initialLine = remaining - unscheduled;
                }

                _lineOfCredit -= unscheduled;
            }

            var scheduled = 0.0;
            if (_drawTerm is null || _drawTerm > 0)
            {
                scheduled = age <= 12 ? _initialDraw : _subsequentDraw;
                if (_drawTerm is { } term) _drawTerm = term - 1;
            }

            var fee = _fee;
            _loan += unscheduled + scheduled + fee;

            // Accrual, on the balance after the draws.
            var loanGrowth = (rate + _line.MipRate / 100.0) / 12;
            var mip = _loan * _line.MipRate / 100.0 / 12;
            _loan += _loan * loanGrowth;
            var interest = _participation * (rate - _line.ServicingFeeMargin / 100.0) / 12;
            _participation += interest;
            // The available line grows as the principal limit does (24 CFR 206.3). The Initial Available
            // Line of Credit does not: it is a dollar amount, "the aggregate of the lines of credit available
            // to borrowers ... during the first twelve month disbursement period" (Exhibit A), drawn down
            // and scaled by terminations only.
            _lineOfCredit *= 1 + loanGrowth;

            // Terminations at month end: the same fraction of every balance of the line.
            var cpr = a.TerminationSpeedPct / 100.0 * ByAge(a.TerminationCprByAge, age) / 100.0;
            var smm = 1 - Math.Pow(1 - cpr, 1.0 / 12);
            var paid = smm * _participation;
            var keep = 1 - smm;
            _participation *= keep;
            _loan *= keep;
            _mca *= keep;
            _lineOfCredit *= keep;
            if (_initialLine is { } init) _initialLine = init * keep;
            _initialDraw *= keep;
            _subsequentDraw *= keep;
            _fee *= keep;

            // The buyout at month end.
            var buyout = 0.0;
            if (_loan >= a.BuyoutThresholdPct / 100.0 * _mca || age >= a.MaximumTermMonths)
            {
                buyout = _participation;
                paid += buyout;
                _participation = 0;
                Open = false;
                p.LinesBoughtOut += 1;
            }

            p.InterestAccrued += share * interest;
            p.Cash += share * paid;
            p.BuyoutCash += share * buyout;
            p.Balance += share * _participation;
            p.LoanBalance += share * (Open ? _loan : 0);
            p.UnscheduledDraws += share * unscheduled;
            p.ScheduledDraws += share * scheduled;
            p.ServicingFeeDraws += share * fee;
            p.MortgageInsurancePremium += share * mip;
        }

        /// <summary>The note rate for month m, in percent.</summary>
        private double RateFor(int m)
        {
            if (_line.RateType == ReverseMortgageRateType.Fixed || m < _line.NextResetMonth)
                return _rate;
            var resets = _line.ResetFrequency == ReverseMortgageResetFrequency.Monthly
                         || (m - _line.NextResetMonth) % 12 == 0;
            if (!resets)
                return _rate;
            var index = _line.IndexForMonth?.Invoke(m)
                        ?? throw new InvalidOperationException($"reverse mortgage line {_line.Id} has no index");
            var target = index + _line.GrossMargin;
            if (_line.AnnualAdjustmentCap is { } cap)
                target = Math.Clamp(target, _rate - cap, _rate + cap);
            _rate = Math.Clamp(target, _line.LifetimeFloor, _line.LifetimeCap);
            return _rate;
        }
    }
}
