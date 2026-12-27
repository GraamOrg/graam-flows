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
///     <para>
///         With <see cref="AccretingPassThroughConfig.SubordinateClasses" />, those classes are the collateral beside
///         ΣPB + DIA: the IO's notional is ΣPB + DIA, its Interest Accrual Amount is what neither the PB classes nor
///         they accrue, and each is paid from what is left after the DIA, its interest and then its principal.
///     </para>
///     <para>
///         Once ΣPB balance + DIA opens a Distribution Date within that tolerance of zero, the group's regular
///         classes are retired: they are paid what they still hold, the IO accrues nothing and its notional
///         closes at zero, and the collateral's later cash is the Residual's. The equality is no longer
///         checked: no regular class is outstanding to hold it.
///     </para>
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
        var subordinate = cfg.SubordinateClasses.Select(n => Class(deal, dynGroup, cfg, n)).ToList();
        var io = cfg.IoClass == null ? null : Class(deal, dynGroup, cfg, cfg.IoClass);
        if (!deferredInterest.TryGetValue(cfg.GroupNum, out var dia))
            dia = cfg.IoDeferredInterestAtClosing;

        var notional = period.BeginBalance;
        var cash = period.ScheduledPrincipal + period.UnscheduledPrincipal + period.RecoveryPrincipal + period.Interest;
        // A held accrual class's interest and the negative principal it accretes by sum to no cash, to a rounding.
        if (cash is < 0 and > -0.005)
            cash = 0;
        if (!originalCollateral.TryGetValue(cfg.GroupNum, out var original))
            originalCollateral[cfg.GroupNum] = original = notional;
        var tolerance = Math.Max(0.01, 1e-6 * original);
        // Retired: the principal-bearing classes and the DIA are within the tolerance of zero. The IO's rate
        // is defined over them, so its Interest Accrual Amount is 0 (computed, it divides cents of collateral
        // by about zero), and once they are paid no regular class is outstanding: what the collateral still
        // pays is the Residual's. A line that terminates at its rate and never reaches a buyout decays to
        // cents over decades, so its group retires long before its collateral does.
        var retired = pb.Sum(c => c.Balance) + dia <= tolerance;
        if (!retired)
            Check(deal, cfg, date, "opens", pb.Sum(c => c.Balance) + dia + subordinate.Sum(c => c.Balance), notional, tolerance);

        // The group's WACR: the classes' rate cap (collat_net_wac) and the IO's rate.
        var wacr = notional > 0 ? accrued / notional * 1200 : 0;
        dynGroup.GroupWac = dynGroup.GroupNetWac = dynGroup.CollateralWac = dynGroup.CollateralNetWac = wacr;
        period.NetWac = wacr;
        // The coupon formulas read this period (VAR, net_wac), as the pay rules' would have set it.
        resetFormulas(period);

        var allTranches = dynGroup.DynamicClasses.SelectMany(dc => dc.DynamicTranches).ToList();
        var pbIaa = pb.Select(c => !retired && c.Balance > 0 ? c.InterestDue(date, rateProvider, allTranches) : 0)
            .ToList();
        var pbBalance = pb.Sum(c => c.Balance);
        // The subordinate classes hold the rest of the collateral, and accrue on it after the others retire.
        var subordinateIaa = subordinate
            .Select(c => c.Balance > 0 ? c.InterestDue(date, rateProvider, allTranches) : 0).ToList();
        var ioNotional = subordinate.Count > 0 ? pbBalance + dia : notional;
        var ioIaa = io == null || retired
            ? 0
            : Math.Max(0, (accrued - pbIaa.Sum() - subordinateIaa.Sum()) * ioNotional / (pbBalance + dia));
        var withSenior = cfg.SubordinateInterestWithSenior ? subordinateIaa.Sum() : 0;
        var totalIaa = pbIaa.Sum() + ioIaa + withSenior;

        if (cfg.PayOrder is { } order)
        {
            // A group with no IO whose document pays its classes in an order: each entry, from what is left.
            var remainingInOrder = PayInOrder(deal, dynGroup, cfg, order, pb, pbIaa, cash, date, rateProvider, allTranches);
            deferredInterest[cfg.GroupNum] = 0;
            if (remainingInOrder > 0)
                PayResidual(dynGroup, date, remainingInOrder);
            if (!retired)
                Check(deal, cfg, date, "closes", pb.Sum(c => c.Balance), period.Balance, tolerance);
            return;
        }

        // 1. Interest, pro rata on the Interest Accrual Amounts; the unpaid part accretes.
        var share = totalIaa > 0 ? Math.Min(1, cash / totalIaa) : 0;
        for (var i = 0; i < pb.Count; i++)
        {
            if (pb[i].Balance <= 0 && pbIaa[i] <= 0)
                continue;
            pb[i].PayInterest(null, date, pbIaa[i] * share, rateProvider, allTranches);
            Accrete(pb[i], date);
        }

        if (cfg.SubordinateInterestWithSenior)
            PayAccruing(subordinate, subordinateIaa.Select(iaa => iaa * share).ToList(), date, rateProvider, allTranches);

        var ioPaid = ioIaa * share;
        dia += ioIaa - ioPaid;
        var remaining = Math.Max(0, cash - totalIaa * share);

        // 2. Principal: the PB classes' share of what is left, pro rata on their balances; retired, all
        // they still hold.
        pbBalance = pb.Sum(c => c.Balance);
        var principal = retired
            ? Math.Min(pbBalance, remaining)
            : pbBalance + dia > 0 ? Math.Min(pbBalance, remaining * pbBalance / (pbBalance + dia)) : 0;
        if (principal > 0)
            foreach (var c in pb.Where(c => c.Balance > 0).ToList())
                c.Pay(date, principal * c.Balance / pbBalance, 0);
        remaining -= principal;

        // 3. The IO's Deferred Interest Amount, last.
        var diaPaid = Math.Min(remaining, dia);
        dia -= diaPaid;
        remaining -= diaPaid;
        deferredInterest[cfg.GroupNum] = dia;
        if (io != null)
            PayIo(io, date, ioNotional,
                retired ? 0 : subordinate.Count > 0 ? pb.Sum(c => c.Balance) + dia : period.Balance,
                ioIaa, ioPaid, dia + diaPaid, diaPaid);

        // The subordinate classes, each in turn: its interest (unless paid above), then its principal.
        for (var i = 0; i < subordinate.Count; i++)
        {
            var c = subordinate[i];
            if (!cfg.SubordinateInterestWithSenior)
            {
                var interest = Math.Min(remaining, subordinateIaa[i]);
                PayAccruing(new[] { c }, new[] { interest }, date, rateProvider, allTranches);
                remaining -= interest;
            }

            var toPrincipal = Math.Min(c.Balance, remaining);
            if (toPrincipal > 0)
                c.Pay(date, toPrincipal, 0);
            remaining -= Math.Max(0, toPrincipal);
        }

        // 4. What is left is the Residual's: "the proceeds of the disposition of any assets remaining …
        // after the Class Principal Balance or Class Notional Balance of each Class of Regular Securities …
        // has been reduced to zero".
        if (remaining > 0)
            PayResidual(dynGroup, date, remaining);

        // Retired, what the others still held is paid: the subordinate classes alone are the collateral, to within
        // that and the tolerance it opened with.
        if (!retired || subordinate.Sum(c => c.Balance) > tolerance)
            Check(deal, cfg, date, "closes", pb.Sum(c => c.Balance) + dia + subordinate.Sum(c => c.Balance), period.Balance,
                retired ? 2 * tolerance : tolerance);
    }

    /// <summary>Pay each accrual class the interest stated for it; the rest of its Interest Accrual Amount accretes.</summary>
    private static void PayAccruing(IReadOnlyList<DynamicClass> classes, IReadOnlyList<double> interest, DateTime date,
        IRateProvider rateProvider, List<DynamicTranche> allTranches)
    {
        for (var i = 0; i < classes.Count; i++)
        {
            if (classes[i].Balance <= 0 && interest[i] <= 0)
                continue;
            classes[i].PayInterest(null, date, interest[i], rateProvider, allTranches);
            Accrete(classes[i], date);
        }
    }

    /// <summary>
    ///     <see cref="AccretingPassThroughConfig.PayOrder" />: each entry, in order, from what is left. An interest
    ///     entry pays min(left, its classes' Interest Accrual Amounts) pro rata on them, and each class's unpaid
    ///     part is added to its principal; a principal entry pays min(left, their balances) pro rata on them.
    ///     Returns what is left. A class paid nothing while one before it is outstanding accretes its whole
    ///     Interest Accrual Amount (an accrual class), as the collateral accretes what it does not pay.
    /// </summary>
    private static double PayInOrder(IDeal deal, DynamicGroup dynGroup, AccretingPassThroughConfig cfg,
        IReadOnlyList<AccretingPay> order, List<DynamicClass> pb, List<double> pbIaa, double cash, DateTime date,
        IRateProvider rateProvider, List<DynamicTranche> allTranches)
    {
        var index = cfg.PrincipalClasses.Select((n, i) => (n, i)).ToDictionary(x => x.n, x => x.i, StringComparer.Ordinal);
        var remaining = cash;
        foreach (var entry in order)
        {
            var classes = entry.Classes.Select(n => index.TryGetValue(n, out var i)
                ? i
                : throw new DealModelingException(deal.DealName,
                    $"Group {cfg.GroupNum}'s pay order names {n}, which its principal classes do not.")).ToList();
            if (entry.Interest)
            {
                var due = classes.Sum(i => pbIaa[i]);
                var paid = Math.Min(remaining, due);
                var share = due > 0 ? paid / due : 0;
                foreach (var i in classes)
                {
                    if (pb[i].Balance <= 0 && pbIaa[i] <= 0)
                        continue;
                    pb[i].PayInterest(null, date, pbIaa[i] * share, rateProvider, allTranches);
                    Accrete(pb[i], date);
                }

                remaining -= paid;
            }
            else
            {
                var balance = classes.Sum(i => pb[i].Balance);
                var principal = Math.Min(balance, remaining);
                if (principal > 0)
                    foreach (var i in classes.Where(i => pb[i].Balance > 0).ToList())
                        pb[i].Pay(date, principal * pb[i].Balance / balance, 0);
                remaining -= principal;
            }
        }

        return Math.Max(0, remaining);
    }

    /// <summary>
    ///     Cash no regular class is owed, booked to the group's Residual class as principal; with none, it is
    ///     left, as any group's unclaimed cash is.
    /// </summary>
    private static void PayResidual(DynamicGroup dynGroup, DateTime date, double amount)
    {
        var residual = dynGroup.DynamicClasses.FirstOrDefault(dc => dc.IsResidual)?.DynamicTranches.FirstOrDefault();
        if (residual != null)
            residual.GetCashflow(date).UnscheduledPrincipal += amount;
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
