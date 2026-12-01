using GraamFlows.Objects.DataObjects;
using GraamFlows.Objects.Util;
using GraamFlows.Util;
using GraamFlows.Waterfall.MarketTranche;

namespace GraamFlows.Waterfall;

/// <summary>
///     One Distribution Date of a collateral group paid as an accreting pass-through
///     (<see cref="AccretingPassThroughConfig" />, graam-flows#208): a Ginnie Mae HECM MBS group, whose
///     collateral pays one amount, its cash, and accretes the rest of the interest it accrues.
///     <list type="number">
///         <item>Each principal-bearing (PB) class's Interest Accrual Amount (IAA) is its balance at its own
///             coupon. The interest-only class's is (the collateral's accrued interest − ΣPB IAA) × its
///             notional (the collateral balance) / (ΣPB balance + its Deferred Interest Amount, DIA).</item>
///         <item>The cash pays min(cash, ΣIAA) pro rata on the IAAs. A PB class's unpaid IAA is added to its
///             principal (an accrual class); the IO's is added to its DIA.</item>
///         <item>What is left × ΣPB / (ΣPB + DIA) is principal, pro rata on the PB balances.</item>
///         <item>What is left then pays the DIA.</item>
///     </list>
///     ΣPB balance + DIA is the collateral balance on every Distribution Date: interest the PB classes are
///     not paid accretes to them and the IO's to its DIA, exactly as the collateral accretes what it does
///     not pay. A period that breaks it by more than 1e-6 of the group's original collateral balance is a
///     modelling error and is refused. The tolerance is the offering documents': their rep lines tie to the
///     stated Trust Assets to within a few dollars, while the classes' faces are the stated amounts.
/// </summary>
public static class AccretingPassThroughPeriod
{
    /// <summary>
    ///     Pay one Distribution Date. <paramref name="deferredInterest" /> carries each group's DIA from one
    ///     date to the next (seeded with the config's DIA at closing).
    /// </summary>
    public static void Run(IDeal deal, DynamicGroup dynGroup, AccretingPassThroughConfig cfg,
        PeriodCashflows period, IRateProvider rateProvider, Dictionary<string, double> deferredInterest,
        Dictionary<string, double> originalCollateral, Action<PeriodCashflows> resetFormulas)
    {
        var date = period.CashflowDate;
        if (period.AccruedInterest is not { } accrued)
            throw new DealModelingException(deal.DealName,
                $"Group {cfg.GroupNum} is paid as an accreting pass-through, but its collateral row of {date:MM/dd/yyyy} " +
                "states no accruedInterest: the IO's interest and the classes' rate cap are read from it.");

        var pb = cfg.PrincipalClasses.Select(n => Class(deal, dynGroup, cfg, n)).ToList();
        var io = cfg.IoClass == null ? null : Class(deal, dynGroup, cfg, cfg.IoClass);
        if (!deferredInterest.TryGetValue(cfg.GroupNum, out var dia))
            dia = cfg.IoDeferredInterestAtClosing;

        var notional = period.BeginBalance;
        var cash = period.ScheduledPrincipal + period.UnscheduledPrincipal + period.RecoveryPrincipal + period.Interest;
        if (!originalCollateral.TryGetValue(cfg.GroupNum, out var original))
            originalCollateral[cfg.GroupNum] = original = notional;
        var tolerance = Math.Max(0.01, 1e-6 * original);
        Check(deal, cfg, date, "opens", pb.Sum(c => c.Balance) + dia, notional, tolerance);

        // The group's WACR: the classes' rate cap (collat_net_wac) and the IO's rate.
        var wacr = notional > 0 ? accrued / notional * 1200 : 0;
        dynGroup.GroupWac = dynGroup.GroupNetWac = dynGroup.CollateralWac = dynGroup.CollateralNetWac = wacr;
        period.NetWac = wacr;
        // The coupon formulas read this period (VAR, net_wac), as the pay rules' would have set it.
        resetFormulas(period);

        var allTranches = dynGroup.DynamicClasses.SelectMany(dc => dc.DynamicTranches).ToList();
        var pbIaa = pb.Select(c => c.Balance > 0 ? c.InterestDue(date, rateProvider, allTranches) : 0).ToList();
        var pbBalance = pb.Sum(c => c.Balance);
        var ioIaa = io == null || pbBalance + dia <= 0
            ? 0
            : Math.Max(0, (accrued - pbIaa.Sum()) * notional / (pbBalance + dia));
        var totalIaa = pbIaa.Sum() + ioIaa;

        // 1. Interest, pro rata on the Interest Accrual Amounts; the unpaid part accretes.
        var share = totalIaa > 0 ? Math.Min(1, cash / totalIaa) : 0;
        for (var i = 0; i < pb.Count; i++)
        {
            if (pb[i].Balance <= 0 && pbIaa[i] <= 0)
                continue;
            pb[i].PayInterest(null, date, pbIaa[i] * share, rateProvider, allTranches);
            Accrete(pb[i], date);
        }

        var ioPaid = ioIaa * share;
        dia += ioIaa - ioPaid;
        var remaining = Math.Max(0, cash - totalIaa * share);

        // 2. Principal: the PB classes' share of what is left, pro rata on their balances.
        pbBalance = pb.Sum(c => c.Balance);
        var principal = pbBalance + dia > 0 ? Math.Min(pbBalance, remaining * pbBalance / (pbBalance + dia)) : 0;
        if (principal > 0)
            foreach (var c in pb.Where(c => c.Balance > 0).ToList())
                c.Pay(date, principal * c.Balance / pbBalance, 0);
        remaining -= principal;

        // 3. The IO's Deferred Interest Amount, last.
        var diaPaid = Math.Min(remaining, dia);
        dia -= diaPaid;
        deferredInterest[cfg.GroupNum] = dia;
        if (io != null)
            PayIo(io, date, notional, period.Balance, ioIaa, ioPaid, dia + diaPaid, diaPaid);

        Check(deal, cfg, date, "closes", pb.Sum(c => c.Balance) + dia, period.Balance, tolerance);
    }

    private static DynamicClass Class(IDeal deal, DynamicGroup dynGroup, AccretingPassThroughConfig cfg, string name) =>
        dynGroup.ClassByName(name) ?? throw new DealModelingException(deal.DealName,
            $"Group {cfg.GroupNum}'s accreting pass-through names class {name}, which is not in the group.");

    /// <summary>A PB class's unpaid Interest Accrual Amount, added to its principal (an accrual class).</summary>
    private static void Accrete(DynamicClass dc, DateTime date)
    {
        var accreted = 0.0;
        foreach (var dynTran in dc.DynamicTranches)
        {
            var cf = dynTran.GetCashflow(date);
            var unpaid = cf.InterestShortfall;
            if (unpaid <= 0)
                continue;
            cf.AccumInterestShortfall -= unpaid;
            cf.CapitalizedInterest += unpaid;
            dynTran.AddToBalance(date, unpaid);
            accreted += unpaid;
        }

        if (accreted <= 0)
            return;
        dc.GetCashflow(date).CapitalizedInterest += accreted;
        dc.AddToBalance(date, accreted);
    }

    /// <summary>
    ///     The IO's period: its notional (the collateral balance) from open to close, the interest it was paid
    ///     on its Interest Accrual Amount, the unpaid part carried as its Deferred Interest Amount, and the DIA
    ///     paid back. Booked on the class and on each of its tranches by its share.
    /// </summary>
    private static void PayIo(DynamicClass io, DateTime date, double notionalOpen, double notionalClose,
        double iaa, double paid, double diaBeforePayback, double diaPaid)
    {
        var classCf = io.GetCashflow(date);
        Book(classCf, 1.0);
        io.AddToBalance(date, notionalClose - io.Balance);
        var total = io.DynamicTranches.Sum(t => t.Balance);
        foreach (var dynTran in io.DynamicTranches)
        {
            var part = total > 0 ? dynTran.Balance / total : 1.0 / io.DynamicTranches.Count;
            Book(dynTran.GetCashflow(date), part);
            dynTran.AddToBalance(date, notionalClose * part - dynTran.Balance);
        }

        void Book(TrancheCashflow cf, double part)
        {
            cf.Coupon = notionalOpen > 0 ? iaa / notionalOpen * 1200 : 0;
            cf.Interest += (paid + diaPaid) * part;
            cf.InterestShortfall = (iaa - paid) * part;
            cf.InterestShortfallPayback += diaPaid * part;
            cf.AccumInterestShortfall = (diaBeforePayback - diaPaid) * part;
        }
    }

    private static void Check(IDeal deal, AccretingPassThroughConfig cfg, DateTime date, string when,
        double classes, double collateral, double tolerance)
    {
        if (Math.Abs(classes - collateral) > tolerance)
            throw new DealModelingException(deal.DealName,
                $"Group {cfg.GroupNum}'s accreting pass-through {when} {date:MM/dd/yyyy} with its principal-bearing " +
                $"classes plus the IO's Deferred Interest Amount at {classes:N2}, not the collateral balance of " +
                $"{collateral:N2}: they must be equal every period.");
    }
}
