using System;
using System.Collections.Generic;
using System.Linq;
using GraamFlows.Objects.DataObjects;
using GraamFlows.Objects.TypeEnum;
using GraamFlows.Triggers;
using GraamFlows.Util;
using GraamFlows.Util.Collections;
using GraamFlows.Util.Functions;
using GraamFlows.Waterfall;
using GraamFlows.Waterfall.MarketTranche;
using GraamFlows.Waterfall.Structures;
using GraamFlows.Waterfall.Structures.PayableStructures;
using SequentialStructure = GraamFlows.Waterfall.Structures.PayableStructures.SequentialStructure;

namespace GraamFlows.RulesEngine
{
    public class RulesHost
    {
        protected class RulesHostSpecifier
        {
            public string Id { get; }

            public RulesHostSpecifier()
            {
                Id = Guid.NewGuid().ToString();
            }
        }


        public List<TriggerValue> TriggerResults { get; set; }
        public DynamicGroup DynamicGroup { get; set; }
        public IEnumerable<DynamicClass> PayRuleDynamicClass { get; set; }
        public PeriodCashflows PeriodCashflows { get; set; }
        protected RulesResults _rulesResults;
        protected IRateProvider _rateProvider { get; set; }
        protected DateTime _cfDate { get; set; }
        // The group whose rates the formula reads: the rule's, or the tranche's own.
        private DynamicGroup _rateGroup;
        protected IEnumerable<DynamicTranche> _allTranches { get; set; }
        protected DynamicTranche _dynamicTranche { get; set; }

        public double usp = 0;
        public double sp = 0;
        public double rp = 0;
        public double dp = 0;
        public double ib = 0;
        public double ccl = 0;
        // Modification Loss Amounts the ladder's notional priorities have written off so far — a
        // loss agency CRT's Cumulative Net Loss Percentage counts and `ccl` cannot see. See
        // DynamicGroup.CumModificationWritedown.
        public double cum_mod_writedown = 0;
        public double net_wac = 0;
        public double eff_wac = 0;
        public double wac = 0;
        public double begin_balance = 0;
        /// <summary>
        ///     Every group's collateral at the beginning of the distribution: "the aggregate Stated
        ///     Principal Balance of the Mortgage Loans" of a deal of several pools (graam-flows#227).
        ///     <c>begin_balance</c> on a deal of one group.
        /// </summary>
        public double deal_begin_balance = 0;
        /// <summary>Collateral months this distribution spends (<see cref="PeriodCashflows.CollateralMonths" />).</summary>
        public double period_months = 1;
        /// <summary>The Fee Basis Amount at the beginning of the Collection Period (<see cref="PeriodCashflows.FeeBasis" />).</summary>
        public double fee_basis = 0;
        /// <summary>The Interest Accrual Period, 30/360 years (<see cref="PeriodCashflows.PeriodYears30360" />).</summary>
        public double period_years_30360 = 1.0 / 12;
        public double forbearance_amt = 0;
        public double bal_at_issuance = 0;
        public double net_loss;
        public double cum_default_amt;
        public double cum_default_pct;
        public double serv_fee_rate;
        public int curr_month;
        public int curr_year;
        public double oc_amt;
        public double oc_pct;
        public double collat_wac;
        public double collat_net_wac;
        // The tranche's own group's WAC / net WAC, always; collat_* blend every group when the group
        // shares a class with another (DynamicGroup.GroupWac).
        public double group_wac;
        public double group_net_wac;
        public double libor_1m => _rateProvider.GetRate(MarketDataInstEnum.Libor1M, _cfDate);
        public double libor_3m => _rateProvider.GetRate(MarketDataInstEnum.Libor3M, _cfDate);
        public double libor_6m => _rateProvider.GetRate(MarketDataInstEnum.Libor6M, _cfDate);
        public double libor_12m => _rateProvider.GetRate(MarketDataInstEnum.Libor12M, _cfDate);
        public double swap_2y => _rateProvider.GetRate(MarketDataInstEnum.Swap2Y, _cfDate);
        public double swap_3y => _rateProvider.GetRate(MarketDataInstEnum.Swap3Y, _cfDate);
        public double swap_4y => _rateProvider.GetRate(MarketDataInstEnum.Swap4Y, _cfDate);
        public double swap_5y => _rateProvider.GetRate(MarketDataInstEnum.Swap5Y, _cfDate);
        public double swap_6y => _rateProvider.GetRate(MarketDataInstEnum.Swap6Y, _cfDate);
        public double swap_7y => _rateProvider.GetRate(MarketDataInstEnum.Swap7Y, _cfDate);
        public double swap_8y => _rateProvider.GetRate(MarketDataInstEnum.Swap8Y, _cfDate);
        public double swap_9y => _rateProvider.GetRate(MarketDataInstEnum.Swap9Y, _cfDate);
        public double swap_10y => _rateProvider.GetRate(MarketDataInstEnum.Swap10Y, _cfDate);
        public double swap_12y => _rateProvider.GetRate(MarketDataInstEnum.Swap12Y, _cfDate);
        public double swap_15y => _rateProvider.GetRate(MarketDataInstEnum.Swap15Y, _cfDate);
        public double swap_20y => _rateProvider.GetRate(MarketDataInstEnum.Swap20Y, _cfDate);
        public double swap_25y => _rateProvider.GetRate(MarketDataInstEnum.Swap25Y, _cfDate);
        public double swap_30y => _rateProvider.GetRate(MarketDataInstEnum.Swap30Y, _cfDate);
        // The SOFR averages, for a coupon formula conditioned on the index ("If 30-day Average SOFR
        // <= 4.40%: SOFR + 6.40%; if above: 0.00%"), which a Floating coupon cannot state.
        public double sofr_30avg => _rateProvider.GetRate(MarketDataInstEnum.Sofr30Avg, _cfDate);
        public double sofr_90avg => _rateProvider.GetRate(MarketDataInstEnum.Sofr90Avg, _cfDate);
        public double sofr_180avg => _rateProvider.GetRate(MarketDataInstEnum.Sofr180Avg, _cfDate);
        // Term SOFR of each tenor (graam-flows#178), for a coupon formula conditioned on it.
        public double term_sofr_1m => _rateProvider.GetRate(MarketDataInstEnum.TermSofr1M, _cfDate);
        public double term_sofr_3m => _rateProvider.GetRate(MarketDataInstEnum.TermSofr3M, _cfDate);
        public double term_sofr_6m => _rateProvider.GetRate(MarketDataInstEnum.TermSofr6M, _cfDate);
        public double term_sofr_12m => _rateProvider.GetRate(MarketDataInstEnum.TermSofr12M, _cfDate);
        // One-Year CMT (#6690), for a coupon formula conditioned on it.
        public double cmt_1y => _rateProvider.GetRate(MarketDataInstEnum.Cmt1Y, _cfDate);
        // The other mortgage indexes (graam-flows#247).
        public double cmt_6m => _rateProvider.GetRate(MarketDataInstEnum.Cmt6M, _cfDate);
        public double cmt_3y => _rateProvider.GetRate(MarketDataInstEnum.Cmt3Y, _cfDate);
        public double cmt_5y => _rateProvider.GetRate(MarketDataInstEnum.Cmt5Y, _cfDate);
        public double tbill_6m => _rateProvider.GetRate(MarketDataInstEnum.TBill6M, _cfDate);
        public double mta_12m => _rateProvider.GetRate(MarketDataInstEnum.Mta12M, _cfDate);
        public double cofi_11 => _rateProvider.GetRate(MarketDataInstEnum.Cofi11, _cfDate);
        public double cmt_10y => _rateProvider.GetRate(MarketDataInstEnum.Cmt10Y, _cfDate);
        public double pmms_30y => _rateProvider.GetRate(MarketDataInstEnum.Pmms30Y, _cfDate);
        public double fed_cofi => _rateProvider.GetRate(MarketDataInstEnum.FedCofi, _cfDate);

        public void Reset(RulesResults rulesResults, List<TriggerValue> triggerResults, DynamicGroup dynGroup, PeriodCashflows periodCf, IEnumerable<DynamicClass> payRuleClass)
        {
            TriggerResults = triggerResults;
            DynamicGroup = dynGroup;
            PayRuleDynamicClass = payRuleClass;
            PeriodCashflows = periodCf;
            _rulesResults = rulesResults;

            // set vars
            sp = periodCf.ScheduledPrincipal;
            usp = periodCf.UnscheduledPrincipal;
            rp = periodCf.RecoveryPrincipal;
            dp = periodCf.DefaultedPrincipal;
            ib = dynGroup.BalanceAtIssuance;
            ccl = periodCf.CumCollateralLoss;
            cum_mod_writedown = dynGroup.CumModificationWritedown + dynGroup.PendingModificationWritedown;
            net_wac = periodCf.NetWac;
            wac = periodCf.WAC;
            begin_balance = periodCf.BeginBalance;
            deal_begin_balance = dynGroup.DynamicDeal is { CollatOpenings.Count: > 0 } owner
                ? owner.CollatOpenings.Values.Sum()
                : periodCf.BeginBalance;
            period_months = periodCf.CollateralMonths;
            fee_basis = periodCf.FeeBasis ?? periodCf.BeginBalance;
            period_years_30360 = periodCf.PeriodYears30360 ?? periodCf.CollateralMonths / 12.0;
            forbearance_amt = periodCf.AccumForbearance;
            eff_wac = periodCf.EffectiveWac;
            bal_at_issuance = dynGroup.Deal.BalanceAtIssuance;
            net_loss = periodCf.CollateralLoss;
            cum_default_amt = periodCf.CumDefaultedPrincipal;
            cum_default_pct = periodCf.CumDefaultedPrincipalPct;
            serv_fee_rate = 1200 * periodCf.ServiceFee / periodCf.BeginBalance;
            curr_month = periodCf.CashflowDate.Month;
            curr_year = periodCf.CashflowDate.Year;
            // Assets minus liabilities, the assets being the pool the notes stand against (a loan
            // awaiting liquidation is still the trust's on a deal that realizes losses on it).
            oc_amt = dynGroup.PoolTheNotesStandAgainst(periodCf) - dynGroup.Balance();
            oc_pct = dynGroup.Balance() / dynGroup.PoolTheNotesStandAgainst(periodCf);
            group_wac = dynGroup.GroupWac;
            group_net_wac = dynGroup.GroupNetWac;
            _rateGroup = dynGroup;
                
            /*// backwards compatibility
            if (dynGroup.GetType().GetMethods().Contains("CollateralWac"))
            {
                collat_wac = dynGroup.CollateralWac;
                collat_net_wac = dynGroup.CollateralNetWac;

                if (payRuleClass != null)
                {
                    foreach (var dynClass in payRuleClass)
                    {
                        dynClass.ClearShortfallInterestSupport();
                    }
                }
            }*/
        }

        public void ResetTrancheFormulas(DynamicTranche tranche, IRateProvider rateProvider, DateTime cfDate, IEnumerable<DynamicTranche> allTranches)
        {
            _dynamicTranche = tranche;
            _rateProvider = rateProvider;
            _cfDate = cfDate;
            _allTranches = allTranches;
            curr_month = _cfDate.Month;
            curr_year = _cfDate.Year;
            collat_wac = tranche.DynamicGroup.CollateralWac;
            collat_net_wac = tranche.DynamicGroup.CollateralNetWac;
            group_wac = tranche.DynamicGroup.GroupWac;
            group_net_wac = tranche.DynamicGroup.GroupNetWac;
            _rateGroup = tranche.DynamicGroup;
            _dynamicTranche.IsInterest = false;
        }

        protected class ClassStructureVars
        {
            public DynamicClass DynamicClass { get; }
            public DynamicGroup DynamicGroup { get; }

            public ClassStructureVars(DynamicClass dynClass, DynamicGroup dynGroup)
            {
                DynamicClass = dynClass;
                DynamicGroup = dynGroup;
            }

            public double creditSupport => DynamicClass.CreditSupport();
            public double cs => creditSupport;
        }

        protected bool PASSED(string triggerName)
        {
            foreach (var trigger in triggerName.Split(','))
            {
                var triggerResult = GetTriggerValue(trigger.Trim());
                if (triggerResult.TriggerResult == false)
                    return false;
            }

            return true;
        }

        protected bool FAILED(string triggerName)
        {
            foreach (var trigger in triggerName.Split(','))
            {
                var triggerResult = GetTriggerValue(trigger.Trim());
                if (triggerResult.TriggerResult == false)
                    return true;
            }

            return false;
        }

        protected bool FAILED_ALL(string triggerName)
        {
            foreach (var trigger in triggerName.Split(','))
            {
                var triggerResult = GetTriggerValue(trigger.Trim());
                if (triggerResult.TriggerResult)
                    return false;
            }

            return true;
        }

        public void SET_VAR(string varName, object valueValue)
        {
            DynamicGroup.SetVariable(varName, valueValue);
        }

        protected double VALUE(string triggerName)
        {
            var triggerResult = GetTriggerValue(triggerName);
            return triggerResult.NumericValue;
        }

        protected void PAY(double amount)
        {
            _rulesResults.Pay(amount);
        }

        protected double VAR(string varName)
        {
            return DynamicGroup.GetVariable(varName, PeriodCashflows.CashflowDate);

            //TODO: Check triggers
        }

        protected double VAR2(string varName)
        {
            double dblVal;

            // check deal vars first
            var dealVar = DynamicGroup.Deal.DealVariables.FirstOrDefault(v => v.VariableName.Equals(varName, StringComparison.InvariantCultureIgnoreCase));
            if (dealVar != null)
            {
                if (double.TryParse(dealVar.VariableValue2, out dblVal))
                    return dblVal;
                throw new Exception($"Variable {varName} is not numeric!");
            }

            // check scheduled variables
            var schedVarFunc = ScheduledVariableIndex.Find(DynamicGroup.Deal, varName);
            if (schedVarFunc != null)
                return schedVarFunc.ValueAt(PeriodCashflows.CashflowDate);

            var dealFv = DynamicGroup.Deal.DealFieldFieldValueByName(DynamicGroup.GroupNum, varName);
            if (dealFv != null)
                return dealFv.ValueNum;

            throw new Exception($"Variable {varName} does not exist as a Deal Variable or Deal Field Value");
        }

        protected ClassStructureVars CLASS(string className)
        {
            return new ClassStructureVars(GetDynamicClass(className), DynamicGroup);
        }

        protected TriggerValue GetTriggerValue(string triggerName)
        {
            var triggerResult = TriggerResults.FirstOrDefault(result => result.TriggerName.Equals(triggerName, StringComparison.InvariantCultureIgnoreCase));
            if (triggerResult == null)
                throw new DealModelingException(DynamicGroup.Deal.DealName, $"Rule requires trigger {triggerName} but does not exist!");
            return triggerResult;
        }

        protected DynamicClass GetDynamicClass(string className)
        {
            var dynamicClass = DynamicGroup.ClassByName(className);
            if (dynamicClass == null)
                throw new DealModelingException(DynamicGroup.Deal.DealName, $"Rule requires class group {className} but does not exist!");
            return dynamicClass;
        }

        protected double MIN(params double[] list)
        {
            return list.Min();
        }

        protected double MAX(params double[] list)
        {
            return list.Max();
        }

        protected double BALANCE(string classOrTag)
        {
            return DynamicGroup.BalanceByClassOrTag(classOrTag);
        }

        protected double BEGIN_BALANCE(string classOrTag)
        {
            return DynamicGroup.BeginBalanceByClassOrTag(classOrTag, PeriodCashflows.CashflowDate);
        }

        /// <summary>
        ///     A group's collateral at the beginning of the distribution, read from any group: "the
        ///     Senior Percentage for the other Mortgage Pool" divides that pool's seniors by its
        ///     loans (graam-flows#227). 0 for a group of the deal whose collateral has ended; a
        ///     number that is no group of the deal is refused.
        /// </summary>
        protected double GROUP_BEGIN_BALANCE(string groupNum)
        {
            var owner = DynamicGroup.DynamicDeal;
            if (owner == null)
                return groupNum == DynamicGroup.GroupNum ? PeriodCashflows.BeginBalance : Missing();
            if (owner.CollatOpenings.TryGetValue(groupNum, out var opening))
                return opening;
            return owner.GetGroup(groupNum) != null ||
                   DynamicGroup.Deal.DealStructures.Any(ds => ds.GroupNum == groupNum)
                ? 0
                : Missing();

            double Missing() => throw new DealModelingException(DynamicGroup.Deal.DealName,
                $"GROUP_BEGIN_BALANCE('{groupNum}'): the deal has no collateral group {groupNum}");
        }

        /// <summary>
        ///     The net WAC of a subgroup's collateral this period, percent per annum, as
        ///     <c>group_net_wac</c> is a group's: "the lesser of 3.50% and the Subgroup 1A WACR" is
        ///     <c>MIN(3.5, SUBGROUP_NET_WAC('1A'))</c>. Of several subgroups together, weighted by their
        ///     balances at the start of the period: <c>SUBGROUP_NET_WAC('5Q,5R')</c> or
        ///     <c>SUBGROUP_NET_WAC('5Q', '5R')</c>. 0 once all their collateral has paid off; a subgroup the
        ///     collateral does not state is refused (graam-flows#271).
        /// </summary>
        protected double SUBGROUP_NET_WAC(params string[] subgroups)
        {
            var names = SubgroupNames(subgroups);
            return SubgroupOwner("SUBGROUP_NET_WAC", names).SubgroupNetWac(_rateGroup.GroupNum, names);
        }

        /// <summary>
        ///     The balance of a subgroup's collateral at the start of the period, or of several together, named
        ///     as for <c>SUBGROUP_NET_WAC</c>. For a rate a document strikes on a subgroup's share: the group's
        ///     WACR "with the Interest Rates for the certificates included in Subgroup 1B assumed to be 3.60%" is
        ///     <c>(SUBGROUP_BEGIN_BALANCE('1A') * SUBGROUP_NET_WAC('1A') + SUBGROUP_BEGIN_BALANCE('1B') * 3.6) /
        ///     SUBGROUP_BEGIN_BALANCE('1A,1B')</c>. 0 once their collateral has paid off.
        /// </summary>
        protected double SUBGROUP_BEGIN_BALANCE(params string[] subgroups)
        {
            var names = SubgroupNames(subgroups);
            return SubgroupOwner("SUBGROUP_BEGIN_BALANCE", names).SubgroupBeginBalance(_rateGroup.GroupNum, names);
        }

        private static List<string> SubgroupNames(IEnumerable<string> subgroups) =>
            subgroups.SelectMany(s => s.Split(',')).Select(s => s.Trim()).ToList();

        private DynamicDeal SubgroupOwner(string function, List<string> names) =>
            _rateGroup.DynamicDeal ?? throw new DealModelingException(_rateGroup.Deal.DealName,
                $"{function}('{string.Join(",", names)}'): the run states no collateral by subgroup.");

        /// <summary>
        /// Prevents a class or tag from recieving any principal
        /// </summary>
        /// <param name="classOrTag"></param>
        protected void LOCKOUT(string classOrTag)
        {
            DynamicGroup.Lockout(PeriodCashflows.CashflowDate, classOrTag);
        }

        protected void LOCKOUT()
        {
            foreach (var dc in PayRuleDynamicClass)
            {
                dc.Lockout(PeriodCashflows.CashflowDate);
            }
        }

        protected void UNLOCK()
        {
            foreach (var payRuleDynClass in PayRuleDynamicClass)
            {
                payRuleDynClass.Unlock(PeriodCashflows.CashflowDate);
            }
        }

        protected void SET_ACCRETION(string accretionClass)
        {
            foreach (var payRuleDynClass in PayRuleDynamicClass)
                payRuleDynClass.SetAccretion(accretionClass);
        }

        protected void SET_PAYMENT_PHASE()
        {
            foreach (var payRuleDynClass in PayRuleDynamicClass)
                payRuleDynClass.SetPaymentPhase(true);
        }

        protected void SET_ACCRUAL_PHASE()
        {
            foreach (var payRuleDynClass in PayRuleDynamicClass)
                payRuleDynClass.SetPaymentPhase(false);
        }

        // returns the percentage of the 
        protected double BEGIN_CLASS_PCT(string classOrTag)
        {
            double balance = DynamicGroup.BeginBalanceByClassOrTag(classOrTag, PeriodCashflows.CashflowDate);
            double dealBalance = PeriodCashflows.BeginBalance;
            return balance / dealBalance;
        }

        protected double CLASS_PCT(string classOrTag)
        {
            double balance = DynamicGroup.BalanceByClassOrTag(classOrTag);
            double dealBalance = PeriodCashflows.Balance;
            return balance / dealBalance;
        }


        protected double SUBORDINATE_BALANCE(string classOrTag)
        {
            var classes = DynamicGroup.ClassesByNameOrTag(classOrTag);
            return classes.Max(dc => dc.SubordinateBalance());
        }

        protected double CREDIT_SUPPORT(string classOrTag)
        {
            var classes = DynamicGroup.ClassesByNameOrTag(classOrTag);
            return classes.Max(dc => dc.CreditSupport());
        }

        protected double BEGIN_CREDIT_SUPPORT(string classOrTag)
        {
            var classes = DynamicGroup.ClassesByNameOrTag(classOrTag);
            return classes.Max(dc => dc.BeginCreditSupport(PeriodCashflows.CashflowDate));
        }

        protected double DETACH_POINT(string classOrTag)
        {
            var classes = DynamicGroup.ClassesByNameOrTag(classOrTag);
            return classes.Max(dc => dc.DetachmentPoint());
        }

        protected double DETACH_POINT()
        {
            return PayRuleDynamicClass.Max(dc => dc.DetachmentPoint());
        }

        protected double BEGIN_DETACH_POINT()
        {
            return PayRuleDynamicClass.Max(dc => dc.BeginDetachmentPoint(PeriodCashflows.CashflowDate));
        }

        protected ProrataStructure PRORATA(params string[] classOrTag)
        {
            var payables = new List<IPayable>();

            foreach (var @class in classOrTag)
            {
                payables.AddRange(DynamicGroup.ClassesByNameOrTag(@class).Cast<IPayable>().ToList());
            }

            return new ProrataStructure(payables);
        }

        protected ProrataStructure PRORATA(string classOrTag1, params IPayable[] payablesIn)
        {
            var payables = new List<IPayable>();
            payables.AddRange(DynamicGroup.ClassesByNameOrTag(classOrTag1).Cast<IPayable>().ToList());
            payables.AddRange(payablesIn);
            return new ProrataStructure(payables);
        }

        protected ProrataStructure PRORATA(string classOrTag1, string classOrTag2, params IPayable[] payablesIn)
        {
            var payables = new List<IPayable>();
            payables.AddRange(DynamicGroup.ClassesByNameOrTag(classOrTag1).Cast<IPayable>().ToList());
            payables.AddRange(DynamicGroup.ClassesByNameOrTag(classOrTag2).Cast<IPayable>().ToList());
            payables.AddRange(payablesIn);
            return new ProrataStructure(payables);
        }

        protected ProrataStructure PRORATA(string classOrTag1, string classOrTag2, string classOrTag3, params IPayable[] payablesIn)
        {
            var payables = new List<IPayable>();
            payables.AddRange(DynamicGroup.ClassesByNameOrTag(classOrTag1).Cast<IPayable>().ToList());
            payables.AddRange(DynamicGroup.ClassesByNameOrTag(classOrTag2).Cast<IPayable>().ToList());
            payables.AddRange(DynamicGroup.ClassesByNameOrTag(classOrTag3).Cast<IPayable>().ToList());
            payables.AddRange(payablesIn);
            return new ProrataStructure(payables);
        }

        protected ProrataStructure PRORATA(params IPayable[] payables)
        {
            return new ProrataStructure(payables);
        }

        protected ShiftingInterestStructure SHIFTI(string shiftiVar, IPayable seniors, IPayable subs)
        {
            return new ShiftingInterestStructure(DynamicGroup, shiftiVar, seniors, subs);
        }

        protected ShiftingInterestStructure SHIFTI(double shiftAmt, IPayable seniors, IPayable subs)
        {
            return new ShiftingInterestStructure(shiftAmt, seniors, subs);
        }

        protected EnhancementCapStructure CSCAP(string shiftiVar, IPayable seniors, IPayable subs)
        {
            return new EnhancementCapStructure(DynamicGroup, shiftiVar, seniors, subs);
        }

        protected EnhancementCapStructure CSCAP(double shiftAmt, IPayable seniors, IPayable subs)
        {
            return new EnhancementCapStructure(shiftAmt, seniors, subs);
        }

        protected TargetBalanceStructure TARGET(string targetVar, IPayable seniors, IPayable subs)
        {
            return new TargetBalanceStructure(DynamicGroup, targetVar, seniors, subs);
        }

        protected SequentialStructure SEQ(params IPayable[] payables)
        {
            return new SequentialStructure(payables);
        }

        /// <summary>
        ///     Principal split by fixed shares, one per leg, in percent ("30.0074920518,69.9925079482"):
        ///     <see cref="SplitStructure" />.
        /// </summary>
        /// <summary>
        ///     Principal split by each subgroup's principal this period, a leg per set of shares
        ///     ("12A=75.0000019701;12B=74.999997756|12A=24.9999980299;12B=25.000002244"):
        ///     <see cref="SubgroupSplitStructure" />.
        /// </summary>
        protected SubgroupSplitStructure SUBGROUP_SPLIT(string shares, params IPayable[] payables)
        {
            if (payables.Any(p => p == null))
                throw new DealModelingException(DynamicGroup.Deal.DealName,
                    "A SUBGROUP_SPLIT leg names a class this deal does not carry; check its tranche names.");
            var weights = new List<IReadOnlyDictionary<string, double>>();
            foreach (var leg in shares.Split('|'))
            {
                var shareOf = new Dictionary<string, double>();
                foreach (var part in leg.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    var pair = part.Split('=');
                    if (pair.Length != 2 || !double.TryParse(pair[1].Trim(),
                            System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var pct))
                        throw new DealModelingException(DynamicGroup.Deal.DealName,
                            $"A SUBGROUP_SPLIT share reads 'subgroup=percent', not '{part}'.");
                    shareOf[pair[0].Trim()] = pct;
                }

                weights.Add(shareOf);
            }

            try
            {
                return new SubgroupSplitStructure(DynamicGroup, weights, payables);
            }
            catch (ArgumentException e)
            {
                throw new DealModelingException(DynamicGroup.Deal.DealName, e.Message);
            }
        }

        protected SplitStructure SPLIT(string shares, params IPayable[] payables)
        {
            var parsed = shares.Split(',')
                .Select(s => double.Parse(s.Trim(), System.Globalization.CultureInfo.InvariantCulture)).ToList();
            if (payables.Any(p => p == null))
                throw new DealModelingException(DynamicGroup.Deal.DealName,
                    "A SPLIT leg names a class this deal does not carry; check its tranche names.");
            try
            {
                return new SplitStructure(parsed, payables);
            }
            catch (ArgumentException e)
            {
                throw new DealModelingException(DynamicGroup.Deal.DealName, e.Message);
            }
        }

        /// <summary>
        ///     A Segment paid down from its own balance, its payments allocated to <paramref name="payable" />:
        ///     <see cref="SegmentStructure" />.
        /// </summary>
        protected SegmentStructure SEGMENT(string name, double balance, IPayable payable)
        {
            try
            {
                return new SegmentStructure(DynamicGroup.Segments, name, balance, payable);
            }
            catch (ArgumentException e)
            {
                throw new DealModelingException(DynamicGroup.Deal.DealName, e.Message);
            }
        }

        protected PlannedAmortizationStructure PAC(string balSchedVar, IPayable senior, IPayable support)
        {
            return new PlannedAmortizationStructure(DynamicGroup, balSchedVar, senior, support);
        }

        protected SinglePlannedAmortizationClass SPAC(string balSchedVar, IPayable spac)
        {
            return new SinglePlannedAmortizationClass(DynamicGroup, balSchedVar, spac);
        }

        protected SplitStructure PROFORMA(IPayable payable, double forma)
        {
            return Proforma(new[] { payable }, new[] { forma });
        }

        protected SplitStructure PROFORMA(IPayable payable1, double forma1, IPayable payable2, double forma2)
        {
            return Proforma(new[] { payable1, payable2 }, new[] { forma1, forma2 });
        }

        protected SplitStructure PROFORMA(IPayable payable1, double forma1, IPayable payable2, double forma2, IPayable payable3, double forma3)
        {
            return Proforma(new[] { payable1, payable2, payable3 }, new[] { forma1, forma2, forma3 });
        }

        /// <summary>
        ///     <c>PROFORMA(A, 0.6, B, 0.4)</c>: a <see cref="SplitStructure" /> whose shares are written as
        ///     fractions. They total 1 to 0.0001, and the last leg takes what the others leave, so no
        ///     cash is lost to their rounding.
        /// </summary>
        protected SplitStructure Proforma(IPayable[] payables, double[] formas)
        {
            if (Math.Abs(formas.Sum() - 1) > 0.0001)
                throw new DealModelingException(DynamicGroup.Deal.DealName,
                    $"Proforma amounts must sum up to 1 otherwise there will be lost cashflow. Sum is {formas.Sum()}");
            var shares = formas.Select(f => f * 100.0).ToList();
            shares[^1] = 100.0 - shares.Take(shares.Count - 1).Sum();
            return new SplitStructure(shares, payables);
        }

        protected FixedStructure FIXED(string @var, IPayable @fixed, IPayable support)
        {
            return new FixedStructure(DynamicGroup, @var, @fixed, support, DynamicGroup.FixedAmounts);
        }
        
        protected ForcedPaydownStructure FORCE_PAYDOWN(IPayable forced, IPayable support)
        {
            return new ForcedPaydownStructure(forced, support);
        }

        protected FixedStructure FIXED(double fixedAmt, IPayable @fixed, IPayable support)
        {
            return new FixedStructure(fixedAmt, @fixed, support, DynamicGroup.FixedAmounts);
        }

        protected SequentialStructure SEQ(params string[] arrClasses)
        {
            // careful to preserve ordering
            var payables = new List<IPayable>();

            foreach (var classes in arrClasses)
            {
                var classesArray = classes.Split(',');
                foreach (var @class in classesArray)
                {
                    var dynSeq = DynamicGroup.ClassByName(@class);
                    if (dynSeq != null)
                        payables.Add(dynSeq);
                    else
                    {
                        var seqGroups = DynamicGroup.ClassesByNameOrTag(@class);
                        foreach (var seqGroup in seqGroups.OrderBy(g => g.DealStructure.SubordinationOrder))
                            payables.Add(seqGroup);
                    }
                }
            }

            return new SequentialStructure(payables);
        }

        protected SequentialStructure SEQ(IPayable payable, string classes)
        {
            // careful to preserve ordering
            var payables = new List<IPayable>();
            payables.Add(payable);
            var classesArray = classes.Split(',');
            foreach (var @class in classesArray)
            {
                var dynSeq = DynamicGroup.ClassByName(@class);
                if (dynSeq != null)
                    payables.Add(dynSeq);
                else
                {
                    var seqGroups = DynamicGroup.ClassesByNameOrTag(@class);
                    foreach (var seqGroup in seqGroups.OrderBy(g => g.DealStructure.SubordinationOrder))
                        payables.Add(seqGroup);
                }
            }

            return new SequentialStructure(payables);
        }

        protected SequentialStructure SEQ(IPayable payable1, IPayable payable2, string classes)
        {
            // careful to preserve ordering
            var payables = new List<IPayable>();
            payables.Add(payable1);
            payables.Add(payable2);
            var classesArray = classes.Split(',');
            foreach (var @class in classesArray)
            {
                var dynSeq = DynamicGroup.ClassByName(@class);
                if (dynSeq != null)
                    payables.Add(dynSeq);
                else
                {
                    var seqGroups = DynamicGroup.ClassesByNameOrTag(@class);
                    foreach (var seqGroup in seqGroups.OrderBy(g => g.DealStructure.SubordinationOrder))
                        payables.Add(seqGroup);
                }
            }

            return new SequentialStructure(payables);
        }

        protected SequentialStructure SEQ(IPayable payable1, IPayable payable2, IPayable payable3, string classes)
        {
            // careful to preserve ordering
            var payables = new List<IPayable>();
            payables.Add(payable1);
            payables.Add(payable2);
            payables.Add(payable3);
            var classesArray = classes.Split(',');
            foreach (var @class in classesArray)
            {
                var dynSeq = DynamicGroup.ClassByName(@class);
                if (dynSeq != null)
                    payables.Add(dynSeq);
                else
                {
                    var seqGroups = DynamicGroup.ClassesByNameOrTag(@class);
                    foreach (var seqGroup in seqGroups.OrderBy(g => g.DealStructure.SubordinationOrder))
                        payables.Add(seqGroup);
                }
            }

            return new SequentialStructure(payables);
        }

        protected SequentialStructure SEQ(string classes, params IPayable[] payablesIn)
        {
            // careful to preserve ordering
            var payables = new List<IPayable>();
            var classesArray = classes.Split(',');
            foreach (var @class in classesArray)
            {
                var dynSeq = DynamicGroup.ClassByName(@class);
                if (dynSeq != null)
                    payables.Add(dynSeq);
                else
                {
                    var seqGroups = DynamicGroup.ClassesByNameOrTag(@class);
                    foreach (var seqGroup in seqGroups.OrderBy(g => g.DealStructure.SubordinationOrder))
                        payables.Add(seqGroup);
                }
            }

            foreach (var payable in payablesIn)
            {
                payables.Add(payable);
            }

            return new SequentialStructure(payables);
        }

        protected IPayable SINGLE(string @class)
        {
            var dynClass = DynamicGroup.ClassByName(@class);
            return dynClass;
        }

        protected void SET_SCHED_STRUCT(IPayable payable)
        {
            DynamicGroup.ScheduledPayable = payable;
        }

        protected void SET_PREPAY_STRUCT(IPayable payable)
        {
            DynamicGroup.PrepayPayable = payable;
        }

        protected void SET_RECOV_STRUCT(IPayable payable)
        {
            DynamicGroup.RecoveryPayable = payable;
        }

        protected void SET_PRIN_STRUCT(IPayable payable)
        {
            SET_SCHED_STRUCT(payable);
            SET_PREPAY_STRUCT(payable);
            SET_RECOV_STRUCT(payable);
        }

        protected void SET_ACC_STRUCT(IPayable payable)
        {
            DynamicGroup.AccrualPayable = payable;
        }

        protected void SET_SPEC_ACC_STRUCT(string className, IPayable payable)
        {
            DynamicGroup.SetAccrualPayableForAccrual(className, payable);
        }

        protected void SET_RESERVE_STRUCT(IPayable payable)
        {
            DynamicGroup.ReservePayable = payable;
        }

        protected void SET_EXCH_STRUCT(string remic, IPayable payable)
        {
            DynamicGroup.SetExchPayableForRemic(remic, payable);
        }

        // Unified waterfall structure commands
        protected void SET_INTEREST_STRUCT(IPayable payable)
        {
            DynamicGroup.InterestPayable = payable;
        }

        protected void SET_WRITEDOWN_STRUCT(IPayable payable)
        {
            DynamicGroup.WritedownPayable = payable;
        }

        protected void SET_EXCESS_STRUCT(IPayable payable)
        {
            DynamicGroup.ExcessPayable = payable;
        }

        protected void SET_TURBO_STRUCT(IPayable payable)
        {
            DynamicGroup.TurboPayable = payable;
        }

        protected void SET_RELEASE_STRUCT(IPayable payable)
        {
            DynamicGroup.ReleasePayable = payable;
        }

        protected void SET_SUPPL_STRUCT(IPayable payable)
        {
            DynamicGroup.SupplementalPayable = payable;
        }

        protected void SET_CAP_CARRYOVER_STRUCT(IPayable payable)
        {
            DynamicGroup.CapCarryoverPayable = payable;
        }

        // --- Modification Loss Priority -------------------------------------------------
        // ML_NOTIONAL / ML_INTEREST build one rung each; SET_MODLOSS_STRUCT takes them in
        // document order. Two verbs rather than one with a flag, so a deal's ladder reads the
        // way the prospectus prints it and a mistyped effect is a compile error, not a number.
        protected ModificationLossRung ML_NOTIONAL(IPayable target)
        {
            return new ModificationLossRung(ModificationLossEffect.Notional,
                RequireRungTarget(target, "NOTIONAL"));
        }

        protected ModificationLossRung ML_NOTIONAL(IPayable target, int expectedClasses)
        {
            return new ModificationLossRung(ModificationLossEffect.Notional,
                RequireRungTarget(target, "NOTIONAL", expectedClasses));
        }

        protected ModificationLossRung ML_INTEREST(IPayable target)
        {
            return new ModificationLossRung(ModificationLossEffect.Interest,
                RequireRungTarget(target, "INTEREST"));
        }

        /// <summary>
        ///     A rung whose classes this deal does not carry is REFUSED, not skipped.
        ///
        ///     SINGLE returns null for a name the roster does not have and PRORATA resolves to
        ///     nothing, so the rung's capacity came out zero and the step moved on. That does not
        ///     lose one priority quietly — it shifts the whole remaining allocation UP the
        ///     ladder, and because the priorities alternate, a single mistyped character turns a
        ///     notional bite (which erodes credit enhancement) into an interest bite (which does
        ///     not). Measured on the STACR sample: mistyping the first rung's class moved
        ///     18,634,842 out of B-3H's notional and into B-2H's interest, with no error.
        /// </summary>
        protected IPayable RequireRungTarget(IPayable target, string effect, int expectedClasses = 0)
        {
            var resolved = target?.Leafs().OfType<DynamicClass>().Count() ?? 0;

            // An ARITY check when the caller states one. "Any leaves at all" let a pro-rata rung
            // half-resolve: PRORATA drops names it cannot find, so `PRORATA('M','MHX')` built a
            // one-class rung whose interest cap was sized for two — measured, 20,000 migrated
            // from an interest bite (which leaves credit enhancement alone) to a notional one
            // (which erodes it), silently. The builder knows how many names it emitted, so it
            // says so and the engine checks the resolution against it.
            if (expectedClasses > 0 && resolved != expectedClasses)
                throw new DealModelingException(DynamicGroup.Deal.DealName,
                    $"A {effect} priority of the Modification Loss Priority names {expectedClasses} "
                    + $"class(es) but only {resolved} resolved against group "
                    + $"'{DynamicGroup.GroupNum}'. A partially-resolved priority is sized for "
                    + "classes it does not allocate to, which moves the allocation up the ladder.");

            if (resolved > 0)
                return target;

            throw new DealModelingException(DynamicGroup.Deal.DealName,
                $"A {effect} priority of the Modification Loss Priority names no class in group "
                + $"'{DynamicGroup.GroupNum}'. Check the rung's tranche names against the tranche "
                + "roster — an unresolvable rung would shift every priority below it up the "
                + "ladder. NOTE: unless the waterfall states its collateral groups, a GROUP_ rule runs "
                + "for every group, so a deal of several groups reaches this for the groups the ladder "
                + "is not about: state each group's own MODIFICATION_LOSS step in the waterfall's groups.");
        }

        protected ModificationLossRung ML_INTEREST(IPayable target, string capClass)
        {
            return ML_INTEREST(target, capClass, 0);
        }

        protected ModificationLossRung ML_INTEREST(IPayable target, string capClass, int expectedClasses)
        {
            // This overload is the ONLY one the unified builder emits for an interest rung, and
            // it used to check nothing: a SINGLE that did not resolve dereferenced null (a raw
            // NullReferenceException, which the controller now faithfully forwards), and a
            // PRORATA that resolved only some of its names sailed through.
            RequireRungTarget(target, "INTEREST", expectedClasses);

            // The cap class must be one of the classes the rung allocates to. A name the target
            // does not contain used to make the rung take NOTHING and cascade to a more senior
            // class, with no log and no exception — the comment claiming the step "reports the
            // skew" was simply false. Refuse instead: a mis-sized rung moves the whole
            // allocation up the stack.
            if (!string.IsNullOrEmpty(capClass) &&
                !target.Leafs().OfType<DynamicClass>().Any(l =>
                    string.Equals(l.Tranche.TrancheName, capClass, StringComparison.OrdinalIgnoreCase)))
                throw new DealModelingException(DynamicGroup.Deal.DealName,
                    $"A Modification Loss Priority caps on the Interest Accrual Amount of "
                    + $"'{capClass}', which is not one of the classes it allocates to.");

            return new ModificationLossRung(ModificationLossEffect.Interest, target, capClass);
        }

        /// <summary>
        ///     An interest priority shared by, and capped at the aggregate of, its classes' Interest
        ///     Accrual Amounts (<see cref="ModificationLossRung.SharedByAccrual" />).
        /// </summary>
        protected ModificationLossRung ML_INTEREST_BY_ACCRUAL(IPayable target, int expectedClasses)
        {
            return new ModificationLossRung(ModificationLossEffect.Interest,
                RequireRungTarget(target, "INTEREST", expectedClasses), sharedByAccrual: true);
        }

        protected void SET_MODLOSS_STRUCT(params ModificationLossRung[] rungs)
        {
            // Order-independent in BOTH directions. Replacing the ladder outright dropped a
            // WriteUpClass a preceding SET_MODLOSS_WRITEUP had set — the exact loss the comment
            // on that method claimed to prevent — and the deal then ran with the junior notional
            // destroyed instead of transferred, which is the credit-enhancement bias this whole
            // step exists to remove. The builder happens to emit the two rules in the safe
            // order; a hand-authored or reordered rule set did not.
            var writeUp = DynamicGroup.ModificationLossLadder?.WriteUpClass;
            DynamicGroup.ModificationLossLadder = new ModificationLossLadder(rungs?.ToList())
            {
                WriteUpClass = writeUp
            };
        }

        // --- Prepayment penalties ----------------------------------------------------------
        // PENALTY_SHARE builds one class's share; SET_PENALTY_STRUCT takes them all. A share
        // whose class does not resolve, a class of more than one tranche, a duplicate class or
        // shares that do not total 100% are refused: each would pay a penalty dollar to the
        // wrong class or to none, and the run would look complete.
        protected PrepaymentPenaltyShare PENALTY_SHARE(IPayable target, double pct)
        {
            if (target is not DynamicClass dynClass)
                throw new DealModelingException(DynamicGroup.Deal.DealName,
                    "A prepayment penalty share names a class this deal does not carry in group " +
                    $"'{DynamicGroup.GroupNum}'. Check the share's tranche against the tranche roster.");
            if (dynClass.DynamicTranches.Count != 1)
                throw new DealModelingException(DynamicGroup.Deal.DealName,
                    $"A prepayment penalty share names '{dynClass.Tranche.TrancheName}', a class of " +
                    $"{dynClass.DynamicTranches.Count} tranches. Name the tranche the penalty is paid to.");
            if (!double.IsFinite(pct) || pct <= 0 || pct > 100)
                throw new DealModelingException(DynamicGroup.Deal.DealName,
                    $"A prepayment penalty share pays '{dynClass.Tranche.TrancheName}' {pct}%; a share " +
                    "is more than 0% and at most 100% of the penalties.");
            return new PrepaymentPenaltyShare(dynClass, pct);
        }

        // A share that follows class balances: multiplierPct x balance(className) / sum of balances(of),
        // the balances taken "before" or "after" the date's payments.
        protected PrepaymentPenaltyShare PENALTY_RATIO(string className, double multiplierPct, string balances,
            params string[] classes) =>
            PenaltyRatio(className, multiplierPct, balances, new[] { className }, classes);

        // The same share by the balances of other classes: the first numeratorCount names are the
        // numerator's, the rest the denominator's.
        protected PrepaymentPenaltyShare PENALTY_RATIO_OF(string className, double multiplierPct, string balances,
            int numeratorCount, params string[] names) =>
            PenaltyRatio(className, multiplierPct, balances, names.Take(numeratorCount).ToArray(),
                names.Skip(numeratorCount).ToArray());

        private PrepaymentPenaltyShare PenaltyRatio(string className, double multiplierPct, string balances,
            string[] numerator, string[] of)
        {
            var target = PenaltyClass(className);
            if (!double.IsFinite(multiplierPct) || multiplierPct <= 0)
                throw new DealModelingException(DynamicGroup.Deal.DealName,
                    $"The prepayment penalty share of '{className}' multiplies its balance ratio by " +
                    $"{multiplierPct}%; state a percent more than 0.");
            var after = string.Equals(balances, "after", StringComparison.OrdinalIgnoreCase);
            var principal = string.Equals(balances, "principal", StringComparison.OrdinalIgnoreCase);
            if (!after && !principal && !string.Equals(balances, "before", StringComparison.OrdinalIgnoreCase))
                throw new DealModelingException(DynamicGroup.Deal.DealName,
                    $"The prepayment penalty share of '{className}' takes its ratio on balances '{balances}'. " +
                    "State \"before\" or \"after\" the date's payments, or \"principal\" for the principal it pays.");
            if (of.Distinct(StringComparer.Ordinal).Count() != of.Length ||
                numerator.Distinct(StringComparer.Ordinal).Count() != numerator.Length)
                throw new DealModelingException(DynamicGroup.Deal.DealName,
                    $"The balance ratio of '{className}'s prepayment penalty share names a class twice.");
            if (numerator.FirstOrDefault(n => !of.Contains(n, StringComparer.Ordinal)) is { } outside)
                throw new DealModelingException(DynamicGroup.Deal.DealName,
                    $"The balance ratio of '{className}'s prepayment penalty share does not name '{outside}' " +
                    "among the classes its balance is divided by.");
            var classes = of.Select(name =>
            {
                var dc = DynamicGroup.ClassByName(name) ?? throw new DealModelingException(DynamicGroup.Deal.DealName,
                    $"The balance ratio of '{className}'s prepayment penalty share names '{name}', a class this " +
                    $"deal does not carry in group '{DynamicGroup.GroupNum}'.");
                // An interest-only class's notional and an exchange class's balance are set after the
                // waterfall runs, and neither is principal of the group's own.
                if (!DynamicGroup.HasOwnPrincipal(dc))
                    throw new DealModelingException(DynamicGroup.Deal.DealName,
                        $"The balance ratio of '{className}'s prepayment penalty share names '{name}', which is not " +
                        "a class with a principal balance of its own (an interest-only, exchange, residual or " +
                        "certificate class).");
                if (dc.DealStructure.GroupNum == "0" && DynamicGroup.DynamicDeal?.DynamicGroups.Count() > 1)
                    throw new DealModelingException(DynamicGroup.Deal.DealName,
                        $"The balance ratio of '{className}'s prepayment penalty share names '{name}', a class " +
                        "several collateral groups pay. Its balance before or after the date's payments is not " +
                        "one group's to read, so this is not supported.");
                return dc;
            }).ToList();
            return new PrepaymentPenaltyShare(target, multiplierPct)
            {
                Ratio = new PrepaymentPenaltyRatio(
                    numerator.Select(n => classes[Array.IndexOf(of, n)]).ToList(), classes, after)
                    { OfPrincipalPaid = principal }
            };
        }

        // The class that takes what the other shares leave.
        protected PrepaymentPenaltyShare PENALTY_REMAINING(string className) =>
            new(PenaltyClass(className), 0) { Remaining = true };

        // A share paid on the first N Distribution Dates of its class, and nothing after.
        protected PrepaymentPenaltyShare PENALTY_THROUGH(PrepaymentPenaltyShare share, int throughPeriod)
        {
            var name = share.Target.Tranche.TrancheName;
            if (throughPeriod < 1)
                throw new DealModelingException(DynamicGroup.Deal.DealName,
                    $"The prepayment penalty share of '{name}' is paid through period {throughPeriod}; the first " +
                    "Distribution Date is period 1.");
            if (share.Remaining)
                throw new DealModelingException(DynamicGroup.Deal.DealName,
                    $"'{name}' takes the remaining prepayment penalties through period {throughPeriod}, so " +
                    "nothing would take them after it. State it with no last period.");
            return share.Through(throughPeriod);
        }

        // A share of one subgroup's penalties, not the group's.
        protected PrepaymentPenaltyShare PENALTY_IN_SUBGROUP(PrepaymentPenaltyShare share, string subgroup) =>
            share.InSubgroup(subgroup);

        private DynamicClass PenaltyClass(string className)
        {
            var dc = DynamicGroup.ClassByName(className) ?? throw new DealModelingException(
                DynamicGroup.Deal.DealName,
                $"A prepayment penalty share names '{className}', a class this deal does not carry in group " +
                $"'{DynamicGroup.GroupNum}'. Check the share's tranche against the tranche roster.");
            if (dc.DynamicTranches.Count != 1)
                throw new DealModelingException(DynamicGroup.Deal.DealName,
                    $"A prepayment penalty share names '{className}', a class of {dc.DynamicTranches.Count} " +
                    "tranches. Name the tranche the penalty is paid to.");
            return dc;
        }

        protected void SET_PENALTY_STRUCT(params PrepaymentPenaltyShare[] shares)
        {
            if (shares == null || shares.Length == 0)
                throw new DealModelingException(DynamicGroup.Deal.DealName,
                    "SET_PENALTY_STRUCT states no share. Name the classes the prepayment penalties are paid to.");
            if (shares.Any(s => s.Subgroup == null) && shares.FirstOrDefault(s => s.Subgroup != null) is { } one)
                throw new DealModelingException(DynamicGroup.Deal.DealName,
                    $"The prepayment penalty share of '{one.Target.Tranche.TrancheName}' is of subgroup {one.Subgroup}'s " +
                    "penalties and another is of the whole group's. State the subgroup of every share, or of none.");
            foreach (var part in shares.GroupBy(s => s.Subgroup))
                ValidatePenaltyShares(part.ToList());
            DynamicGroup.PrepaymentPenaltyAllocation = new PrepaymentPenaltyAllocation(shares.ToList());
        }

        // The shares of one body of penalties, the group's or a subgroup's: each class once, all of it paid.
        private void ValidatePenaltyShares(IReadOnlyList<PrepaymentPenaltyShare> shares)
        {
            var duplicate = shares.GroupBy(s => s.Target).FirstOrDefault(g => g.Count() > 1);
            if (duplicate != null)
                throw new DealModelingException(DynamicGroup.Deal.DealName,
                    $"'{duplicate.Key.Tranche.TrancheName}' is named by two prepayment penalty shares. " +
                    "Name each class once, with its whole share.");
            var remaining = shares.Where(s => s.Remaining).Select(s => s.Target.Tranche.TrancheName).ToList();
            if (remaining.Count > 1)
                throw new DealModelingException(DynamicGroup.Deal.DealName,
                    $"'{string.Join("' and '", remaining)}' each take the remaining prepayment penalties. One class does.");
            var varying = shares.FirstOrDefault(s => s.Ratio != null || s.ThroughPeriod != null);
            var covers = remaining.Count == 0 && PrepaymentPenaltyAllocation.RatiosCoverAll(shares);
            if (varying != null && remaining.Count == 0 && !covers)
                throw new DealModelingException(DynamicGroup.Deal.DealName,
                    $"The prepayment penalty share of '{varying.Target.Tranche.TrancheName}' changes from date to " +
                    "date, and no class takes the remaining penalties, so part of them would be paid to no one. " +
                    "State the class that takes them (\"remaining\": true).");
            // Fixed shares are all paid on the first date, so more than 100% of them is a misstatement.
            // Ratios are not known until the date: there the shares are met in order until none is left.
            var fixedTotal = shares.Where(s => s.Ratio == null).Sum(s => s.Pct);
            if (remaining.Count > 0 && fixedTotal > 100.0 + PrepaymentPenaltyAllocation.TotalTolerancePct)
                throw new DealModelingException(DynamicGroup.Deal.DealName,
                    "The fixed prepayment penalty shares of " +
                    $"'{string.Join("', '", shares.Where(s => s.Ratio == null && !s.Remaining).Select(s => s.Target.Tranche.TrancheName))}' " +
                    $"total {fixedTotal}%, more than the penalties collected.");
            var total = shares.Sum(s => s.Pct);
            if (remaining.Count == 0 && !covers && Math.Abs(total - 100.0) > PrepaymentPenaltyAllocation.TotalTolerancePct)
                throw new DealModelingException(DynamicGroup.Deal.DealName,
                    $"The prepayment penalty shares total {total}%, not 100%. A document pays all the " +
                    "penalties it collects; state where each part goes.");
        }

        protected void SET_MODLOSS_WRITEUP(string className)
        {
            DynamicGroup.ModificationLossLadder ??= new ModificationLossLadder(null);

            // REFUSE an unresolvable name. ClassByName returns null for a class the roster
            // spells differently ("A-H" vs "AH", and assembly emits both), the transfer is then
            // skipped by the null guard in the step, and the run looks complete while giving
            // credit support (S-X)/(T-X) instead of the document's (S-X)/T — the higher ratio,
            // so a Minimum Credit Enhancement Test trips LATE. Silent, and in the dangerous
            // direction on a deal whose test opens with 0.63bp of headroom.
            var writeUpClass = DynamicGroup.ClassByName(className)
                ?? throw new DealModelingException(DynamicGroup.Deal.DealName,
                    $"The Modification Loss Priority names '{className}' as the class its notional "
                    + "priorities are transferred to, but this deal has no such class. Check the "
                    + "spelling against the tranche roster.");
            DynamicGroup.ModificationLossLadder.WriteUpClass = writeUpClass;
        }

        protected void SET_SUPPL_CONFIG(string capVariable, string subTranches, string seniorTranches)
        {
            DynamicGroup.SupplementalCapVariable = capVariable;
            DynamicGroup.SupplementalOfferedTranches = subTranches.Split(',').Select(t => t.Trim()).ToList();
            DynamicGroup.SupplementalSeniorTranches = seniorTranches.Split(',').Select(t => t.Trim()).ToList();
        }

        protected double COUPON(params string[] trancheList)
        {
            double interest = 0;
            foreach (var tranDelim in trancheList)
            {
                foreach (var tranName in tranDelim.Split(','))
                {
                    var tran = _allTranches.SingleByName(
                        t => t.Tranche.TrancheName,
                        tranName,
                        $"RulesHost.COUPON (deal '{DynamicGroup.Deal.DealName}'): tranche reference");
                    var tranCf = tran.GetCashflow(_cfDate);
                    interest += tran.Interest(tranCf, _rateProvider, _allTranches);
                }
            }

            return COUPON(interest);
        }

        protected double COUPON(double interest)
        {
            var tcf = _dynamicTranche.GetCashflow(_cfDate);
            var balance = _dynamicTranche.TrancheBalance(tcf);
            var frac = _dynamicTranche.YearFraction(_cfDate);
            var cpn = interest / (balance * .01 * frac * _dynamicTranche.ResetSlope());
            return cpn;
        }
      
        protected double COUPON(string tranche, double weight)
        {
            double interest = 0;
            var tran = LookupTranche(tranche, "RulesHost.COUPON");
            var tranCf = tran.GetCashflow(_cfDate);
            interest += tran.Interest(tranCf, _rateProvider, _allTranches) * weight;

            return COUPON(interest);
        }

        protected double COUPON(string tranche1, double weight1, string tranche2, double weight2)
        {
            double interest = 0;

            // tranche 1
            var tran = LookupTranche(tranche1, "RulesHost.COUPON");
            var tranCf = tran.GetCashflow(_cfDate);
            interest += tran.Interest(tranCf, _rateProvider, _allTranches) * weight1;

            // tranche 2
            tran = LookupTranche(tranche2, "RulesHost.COUPON");
            tranCf = tran.GetCashflow(_cfDate);
            interest += tran.Interest(tranCf, _rateProvider, _allTranches) * weight2;

            return COUPON(interest);
        }

        protected double COUPON(string tranche1, double weight1, string tranche2, double weight2, string tranche3, double weight3)
        {
            double interest = 0;

            // tranche 1
            var tran = LookupTranche(tranche1, "RulesHost.COUPON");
            var tranCf = tran.GetCashflow(_cfDate);
            interest += tran.Interest(tranCf, _rateProvider, _allTranches) * weight1;

            // tranche 2
            tran = LookupTranche(tranche2, "RulesHost.COUPON");
            tranCf = tran.GetCashflow(_cfDate);
            interest += tran.Interest(tranCf, _rateProvider, _allTranches) * weight2;

            // tranche 3
            tran = LookupTranche(tranche3, "RulesHost.COUPON");
            tranCf = tran.GetCashflow(_cfDate);
            interest += tran.Interest(tranCf, _rateProvider, _allTranches) * weight3;

            return COUPON(interest);
        }

        protected double INTEREST(string tranche, double weight)
        {
            double interest = 0;
            var tran = LookupTranche(tranche, "RulesHost.INTEREST");
            var tranCf = tran.GetCashflow(_cfDate);
            interest += tran.Interest(tranCf, _rateProvider, _allTranches) * weight;
            _dynamicTranche.IsInterest = true;
            return interest;
        }

        protected DynamicTranche LookupTranche(string tranche, string contextLabel) =>
            _allTranches.SingleByName(
                t => t.Tranche.TrancheName,
                tranche,
                $"{contextLabel} (deal '{DynamicGroup.Deal.DealName}'): tranche reference");

        protected double INTEREST(string tranche1, double weight1, string tranche2, double weight2)
        {
            double interest = 0;
            interest += INTEREST(tranche1, weight1);
            interest += INTEREST(tranche2, weight2);
            return interest;
        }

        protected double INTEREST(string tranche1, double weight1, string tranche2, double weight2, string tranche3, double weight3)
        {
            double interest = 0;
            interest += INTEREST(tranche1, weight1);
            interest += INTEREST(tranche2, weight2);
            interest += INTEREST(tranche3, weight3);
            return interest;
        }

        protected double IF(bool cond, double if_true, double if_false = 0)
        {
            if (cond)
                return if_true;
            return if_false;
        }
      
        protected double WAC(params string[] trancheList)
        {
            double interest = 0;
            double balance = 0;
            foreach (var tranDelim in trancheList)
            {
                foreach (var tranName in tranDelim.Split(','))
                {
                    var tran = _allTranches.SingleByName(
                        t => t.Tranche.TrancheName,
                        tranName,
                        $"RulesHost.WAC (deal '{DynamicGroup.Deal.DealName}'): tranche reference");
                    var tranCf = tran.GetCashflow(_cfDate);
                    interest += tran.Interest(tranCf, _rateProvider, _allTranches);
                    balance += tran.BeginBalance(_cfDate);
                }
            }

            return 1200.0 * interest / balance;
        }

        public void SUPPORT_INTEREST_SHORTFALL(params string[] trancheList)
        {
            foreach (var payRuleClass in PayRuleDynamicClass)
            {
                foreach (var dynClassItem in trancheList)
                {
                    foreach (var dynClass in dynClassItem.Split(','))
                    {
                        payRuleClass.AddShortfallInterestSupport(dynClass);
                    }
                }
            }
        }
    }
}