using GraamFlows.Objects.TypeEnum;

namespace GraamFlows.Objects.DataObjects;

public interface ITranche
{
    IDeal Deal { get; set; }
    string DealName { get; }
    string TrancheName { get; }
    string CouponType { get; }
    string CashflowType { get; }
    string Cusip { get; }
    double OriginalBalance { get; }
    DateTime StatedMaturityDate { get; }
    DateTime LegalMaturityDate { get; }
    DateTime FirstPayDate { get; }
    /// <summary>
    ///     Start of the first accrual period. Where the class states it (<see cref="StatesAccrualStart" />)
    ///     it is the document's own date, and the period ends <see cref="PayDelay" /> days before the
    ///     first Payment Date.
    /// </summary>
    DateTime FirstSettleDate { get; }

    /// <summary>
    ///     The request states this class's accrual start; false when <see cref="FirstSettleDate" /> was
    ///     derived from the closing date or the first Payment Date.
    /// </summary>
    bool StatesAccrualStart => false;
    int PayFrequency { get; }
    int PayDelay { get; }
    int PayDay { get; }
    string BusinessDayConvention { get; set; }
    string DayCount { get; }
    string HolidayCalendar { get; }
    string FloaterIndex { get; }
    double FloaterSpread { get; }
    double ResetSlope { get; }
    double Cap { get; }
    double Floor { get; }
    double Factor { get; set; }

    /// <summary>
    /// What the class had been written down by, and not yet written back up, when the run starts
    /// (graam-harmony#6199 Q13): a run from a trustee date carries the write-downs taken before it,
    /// so WRITEUP and the turbo's pay-back can restore them. Zero unless the request states it.
    /// </summary>
    double WrittenDown => 0;
    double FixedCoupon { get; }
    string TrancheType { get; }
    string ClassReference { get; }
    CashflowType CashflowTypeEnum { get; }
    CouponType CouponTypeEnum { get; }
    TrancheTypeEnum TrancheTypeEnum { get; }
    MarketDataInstEnum FloaterIndexEnum { get; }
    bool IsPseudo { get; }

    /// <summary>A CMBS vertical interest: it takes its percentage of every amount distributed.</summary>
    bool VerticalInterest { get; }
    string CouponFormula { get; }

    /// <summary>
    ///     The class's Formula coupon is its OWN stated coupon (a printed rate the document gives the
    ///     class, written as a formula, e.g. a floater's first-period Initial Interest Rate wrapped around
    ///     its formula), not one derived from the deal (a WAC of its components). An exchange class marked
    ///     so splits its components' interest by it, as one with a Fixed or Floating coupon does.
    /// </summary>
    bool StatedCoupon => false;

    /// <summary>
    ///     A Guaranteed Maturity Class's guaranteed maturity: the Payment Date in this month (or the
    ///     first after it) on which the class's remaining balance, after that Payment Date's principal,
    ///     is paid in full by the guarantor, and the class retires. Its components (the underlying
    ///     class it is paid from) go on paying; only this class, and what follows it, ends. Null for
    ///     every other class.
    /// </summary>
    DateTime? GuaranteedMaturityDate => null;

    /// <summary>
    ///     A note paid outside the overcollateralization (Exeter's Class N): it is not one of the
    ///     notes the overcollateralization is measured against, and it is paid only from what is left
    ///     after the notes the target is measured against are paid to it, its interest and then its
    ///     principal, ahead of the certificate.
    /// </summary>
    bool OutsideOvercollateralization => false;
    string Description { get; }
    int InterestPriority { get; }
    ReserveAccountConfig? ReserveConfig { get; }
}